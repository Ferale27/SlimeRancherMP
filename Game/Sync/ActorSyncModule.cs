using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Core;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game.Sync
{
    /// <summary>
    /// Handles authoritative actor simulation sync, spatial batching with zero per-tick
    /// list allocations, unified Host/Client ActorIds, and Vacpack ownership handoffs.
    /// </summary>
    public sealed class ActorSyncModule
    {
        private static readonly FieldInfo GameModelNextActorIdField = AccessTools.Field(typeof(GameModel), "nextActorId");

        public static void BumpClientNextActorId()
        {
            if (SceneContext.Instance == null || SceneContext.Instance.GameModel == null || GameModelNextActorIdField == null) return;
            try
            {
                object val = GameModelNextActorIdField.GetValue(SceneContext.Instance.GameModel);
                if (val is long)
                {
                    long cur = (long)val;
                    if (cur < 100000000L)
                    {
                        GameModelNextActorIdField.SetValue(SceneContext.Instance.GameModel, cur + 100000000L);
                    }
                }
            }
            catch { }
        }

        private static readonly MethodInfo BreakOpenMethod = AccessTools.Method(typeof(BreakOnImpactBase), "BreakOpen");
        private static readonly FieldInfo ActorModelTransformField = AccessTools.Field(typeof(ActorModel), "transform");
        private static readonly FieldInfo IdentifiableModelField = AccessTools.Field(typeof(Identifiable), "model");

        private static long SafeGetActorId(Identifiable idComp)
        {
            if (idComp == null) return 0;
            if (IdentifiableModelField != null)
            {
                ActorModel am = IdentifiableModelField.GetValue(idComp) as ActorModel;
                return am != null ? am.actorId : 0;
            }
            return 0;
        }

        private static readonly MethodInfo InstantiateActorWithIdMethod = AccessTools.Method(
            typeof(GameModel),
            "InstantiateActor",
            new Type[]
            {
                typeof(long),
                typeof(GameObject),
                typeof(RegionRegistry.RegionSetId),
                typeof(Vector3),
                typeof(Quaternion),
                typeof(bool),
                typeof(bool)
            });
        private struct ActorDistPair
        {
            public ActorModel Model;
            public float DistSqr;
            public int PlayerIdx;
        }

        private struct SentState
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public float Scale;
            public byte ResState;
            public float LastSentTime;
        }

        private sealed class OwnerRecord
        {
            public int PeerId;
            public float LastHeartbeat;
        }

        private readonly Dictionary<long, GameObject> _remoteActorsByHostId = new Dictionary<long, GameObject>();
        private readonly Dictionary<int, long> _instanceIdToHostId = new Dictionary<int, long>();
        private readonly Dictionary<long, float> _pendingDestroyIds = new Dictionary<long, float>();

        private readonly Dictionary<long, GameObject> _hostActorsById = new Dictionary<long, GameObject>();
        private readonly Dictionary<long, SentState> _lastSentActorStates = new Dictionary<long, SentState>();
        private readonly Dictionary<long, OwnerRecord> _actorOwners = new Dictionary<long, OwnerRecord>();

        // Pre-allocated scratch buffers to avoid GC pressure at 15 Hz
        private readonly List<long> _cleanupIds = new List<long>(64);
        private readonly List<ActorDistPair> _candidatesBuffer = new List<ActorDistPair>(256);
        private readonly List<ActorModel> _toSendBuffer = new List<ActorModel>(128);
        private readonly List<byte> _toSendResStates = new List<byte>(128);
        private readonly List<float> _toSendScales = new List<float>(128);
        private readonly List<Vector3> _playerPosBuffer = new List<Vector3>(16);
        private readonly List<int> _perPlayerSelectedCount = new List<int>(16);
        private readonly List<bool> _candidateSelectedFlags = new List<bool>(256);

        private float _nextActorBatchTime;

        public int IndexedRemoteActorCount { get { return _remoteActorsByHostId.Count; } }

        public void Reset()
        {
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();
            _pendingDestroyIds.Clear();
            _hostActorsById.Clear();
            _lastSentActorStates.Clear();
            _actorOwners.Clear();
            _cleanupIds.Clear();
            _candidatesBuffer.Clear();
            _toSendBuffer.Clear();
            _toSendResStates.Clear();
            _toSendScales.Clear();
            _playerPosBuffer.Clear();
            _perPlayerSelectedCount.Clear();
            _candidateSelectedFlags.Clear();
        }

        public void ClearClientActorsMap()
        {
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();
        }

        public void Tick(NetworkManager net, float now)
        {
            if (SessionAuthority.IsClientMode)
            {
                ExpirePendingDestroys(now);
            }

            if (SessionAuthority.IsLocalAuthority)
            {
                ExpireStaleOwners(now);

                if (Plugin.Instance != null && Plugin.Instance.SyncActors.Value && now >= _nextActorBatchTime)
                {
                    _nextActorBatchTime = now + 0.066f; // ~15 Hz
                    SendNearbyActorBatch(net, now);
                }
            }
        }

        public void IndexLoadedClientActors()
        {
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();

            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                Identifiable idComp = all[i];
                if (idComp == null || idComp.gameObject == null) continue;
                if (!WorldSyncController.IsSyncableIdent(idComp.id)) continue;

                long actorId = SafeGetActorId(idComp);
                if (actorId > 0)
                {
                    AttachPuppetComponent(actorId, idComp.gameObject, idComp.transform.position, idComp.transform.rotation);
                }
            }
        }

        public void AttachPuppetComponent(long hostActorId, GameObject go, Vector3 pos, Quaternion rot)
        {
            PuppetActor puppet = go.GetComponent<PuppetActor>();
            if (puppet == null) puppet = go.AddComponent<PuppetActor>();
            puppet.HostActorId = hostActorId;
            puppet.SetTarget(pos, rot);
            puppet.SetLocalOwnership(false);

            ResourceCycle rc = go.GetComponent<ResourceCycle>();
            Vacuumable vac = go.GetComponent<Vacuumable>();
            Rigidbody rb = go.GetComponent<Rigidbody>();
            if (rc != null)
            {
                WorldSyncController.BeginApplyingRemote();
                try
                {
                    PuppetActor.DetachResourceFromJoint(rc);
                }
                finally
                {
                    WorldSyncController.EndApplyingRemote();
                }

                if (PuppetActor.GetResourceState(rc) != ResourceCycle.State.UNRIPE)
                {
                    if (rb != null && rb.isKinematic) rb.isKinematic = false;
                    if (vac != null && rc.vacuumableWhenRipe && !vac.enabled) vac.enabled = true;
                }
            }
            if (vac != null && vac.isCaptive() && !PuppetActor.IsLocalPlayerVacJoint(vac.CaptiveToJoint()))
            {
                vac.release();
            }

            _remoteActorsByHostId[hostActorId] = go;
            _instanceIdToHostId[go.GetInstanceID()] = hostActorId;
        }

        public void RegisterOrDeduplicateClientActor(long actorId, Identifiable.Id ident, GameObject go)
        {
            if (go == null || actorId <= 0 || !WorldSyncController.IsSyncableIdent(ident)) return;

            GameObject existing;
            if (IsPendingDestroyOnClient(actorId) || (_remoteActorsByHostId.TryGetValue(actorId, out existing) && existing != null && existing != go))
            {
                WorldSyncController.DestroyTempClientObject(go);
                return;
            }

            AttachPuppetComponent(actorId, go, go.transform.position, go.transform.rotation);
        }

        public void RegisterHostActor(long actorId, GameObject go)
        {
            if (actorId > 0 && go != null)
            {
                _hostActorsById[actorId] = go;
            }
        }

        public bool IsHostActorOwnedByClient(GameObject go)
        {
            if (go == null || _actorOwners.Count == 0) return false;
            long actorId = Identifiable.GetActorId(go);
            return actorId > 0 && _actorOwners.ContainsKey(actorId);
        }

        public bool IsMappedRemoteActor(GameObject obj)
        {
            return obj != null && _instanceIdToHostId.ContainsKey(obj.GetInstanceID());
        }

        public long GetMappedHostActorId(GameObject obj)
        {
            if (obj == null) return 0;
            long id;
            return _instanceIdToHostId.TryGetValue(obj.GetInstanceID(), out id) ? id : 0;
        }

        public void ReleaseOwnershipsForPeer(int peerId)
        {
            if (_actorOwners.Count == 0) return;
            _cleanupIds.Clear();
            foreach (KeyValuePair<long, OwnerRecord> kv in _actorOwners)
            {
                if (kv.Value.PeerId == peerId) _cleanupIds.Add(kv.Key);
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                _actorOwners.Remove(_cleanupIds[i]);
            }
        }

        public void RebuildHostActorCacheIfEmpty()
        {
            if (_hostActorsById.Count > 0) return;
            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == null || all[i].gameObject == null) continue;
                long id = SafeGetActorId(all[i]);
                if (id > 0) _hostActorsById[id] = all[i].gameObject;
            }
        }

        public void FillSortedNearbyActors(NetworkManager net, string instanceId, float maxDistSqr, int maxCount, List<ActorModel> outActors)
        {
            outActors.Clear();
            _candidatesBuffer.Clear();
            _playerPosBuffer.Clear();

            Dictionary<long, ActorModel> allActors = SceneContext.Instance.GameModel.AllActors();
            if (allActors == null || allActors.Count == 0) return;

            string normInst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (SessionIdentity.LocalInstanceId == normInst && SceneContext.Instance.Player != null)
            {
                _playerPosBuffer.Add(SceneContext.Instance.Player.transform.position);
            }

            foreach (RemotePlayerInfo rp in net.RemotePlayers)
            {
                if (SessionIdentity.NormalizeInstanceId(rp.InstanceId) == normInst)
                {
                    _playerPosBuffer.Add(rp.Position);
                }
            }

            int playerCount = _playerPosBuffer.Count;
            if (playerCount == 0) return;

            foreach (ActorModel am in allActors.Values)
            {
                if (am == null || !WorldSyncController.IsSyncableIdent(am.ident)) continue;

                Vector3 actorPos = am.GetPos();
                float minD2 = float.MaxValue;
                int bestPlayerIdx = 0;
                for (int i = 0; i < playerCount; i++)
                {
                    float d2 = (actorPos - _playerPosBuffer[i]).sqrMagnitude;
                    if (d2 < minD2)
                    {
                        minD2 = d2;
                        bestPlayerIdx = i;
                    }
                }

                if (minD2 <= maxDistSqr)
                {
                    _candidatesBuffer.Add(new ActorDistPair { Model = am, DistSqr = minD2, PlayerIdx = bestPlayerIdx });
                }
            }

            _candidatesBuffer.Sort(delegate (ActorDistPair a, ActorDistPair b)
            {
                return a.DistSqr.CompareTo(b.DistSqr);
            });

            int totalCandidates = _candidatesBuffer.Count;
            if (playerCount <= 1 || totalCandidates <= maxCount)
            {
                int limit = Math.Min(maxCount, totalCandidates);
                for (int i = 0; i < limit; i++)
                {
                    outActors.Add(_candidatesBuffer[i].Model);
                }
                return;
            }

            _perPlayerSelectedCount.Clear();
            for (int p = 0; p < playerCount; p++)
            {
                _perPlayerSelectedCount.Add(0);
            }

            _candidateSelectedFlags.Clear();
            for (int i = 0; i < totalCandidates; i++)
            {
                _candidateSelectedFlags.Add(false);
            }

            // Guarantee each player receives nearby actors even when another player's ranch is crowded
            int perPlayerQuota = Math.Max(48, maxCount / playerCount);
            for (int i = 0; i < totalCandidates && outActors.Count < maxCount; i++)
            {
                int pIdx = _candidatesBuffer[i].PlayerIdx;
                if (_perPlayerSelectedCount[pIdx] < perPlayerQuota)
                {
                    _perPlayerSelectedCount[pIdx]++;
                    _candidateSelectedFlags[i] = true;
                    outActors.Add(_candidatesBuffer[i].Model);
                }
            }

            for (int i = 0; i < totalCandidates && outActors.Count < maxCount; i++)
            {
                if (!_candidateSelectedFlags[i])
                {
                    outActors.Add(_candidatesBuffer[i].Model);
                }
            }
        }

        private Transform GetHostActorTransform(ActorModel am)
        {
            if (am == null) return null;
            GameObject cachedGo;
            if (_hostActorsById.TryGetValue(am.actorId, out cachedGo) && cachedGo != null)
            {
                return cachedGo.transform;
            }
            if (ActorModelTransformField != null)
            {
                Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                if (tr != null)
                {
                    _hostActorsById[am.actorId] = tr.gameObject;
                    return tr;
                }
            }
            return null;
        }

        private void GetHostActorResourceState(ActorModel am, Transform tr, out float scale, out byte resState)
        {
            scale = (tr != null) ? tr.localScale.x : 1f;
            resState = 255;
            ProduceModel pm = am as ProduceModel;
            if (pm != null)
            {
                resState = (byte)pm.state;
            }
            else if (tr != null)
            {
                ResourceCycle rc = tr.GetComponent<ResourceCycle>();
                if (rc != null)
                {
                    resState = (byte)PuppetActor.GetResourceState(rc);
                }
            }
        }

        private void SendNearbyActorBatch(NetworkManager net, float now)
        {
            string instanceId = SessionIdentity.LocalInstanceId;
            FillSortedNearbyActors(net, instanceId, 80f * 80f, 260, _toSendBuffer);
            if (_toSendBuffer.Count == 0) return;

            _toSendResStates.Clear();
            _toSendScales.Clear();
            int sendCount = 0;
            for (int i = 0; i < _toSendBuffer.Count; i++)
            {
                ActorModel am = _toSendBuffer[i];
                if (_actorOwners.ContainsKey(am.actorId)) continue;

                Vector3 pos = am.GetPos();
                Quaternion rot = am.GetRot();
                float scale;
                byte resState;
                Transform tr = GetHostActorTransform(am);
                GetHostActorResourceState(am, tr, out scale, out resState);

                SentState prev;
                bool hasPrev = _lastSentActorStates.TryGetValue(am.actorId, out prev);

                bool moved = !hasPrev
                    || (pos - prev.Pos).sqrMagnitude > 0.002f
                    || Quaternion.Angle(rot, prev.Rot) > 1.5f
                    || Mathf.Abs(scale - prev.Scale) > 0.02f
                    || resState != prev.ResState
                    || (now - prev.LastSentTime) >= 0.9f;

                if (moved)
                {
                    _toSendBuffer[sendCount++] = am;
                    _toSendScales.Add(scale);
                    _toSendResStates.Add(resState);
                    _lastSentActorStates[am.actorId] = new SentState
                    {
                        Pos = pos,
                        Rot = rot,
                        Scale = scale,
                        ResState = resState,
                        LastSentTime = now
                    };
                }
            }

            if (sendCount == 0) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(instanceId);
                pw.WriteInt32(sendCount);
                for (int i = 0; i < sendCount; i++)
                {
                    ActorModel am = _toSendBuffer[i];
                    pw.WriteInt64(am.actorId);
                    pw.WriteInt32((int)am.ident);
                    pw.WriteInt32((int)am.currRegionSetId);
                    pw.WriteVector3(am.GetPos());
                    pw.WriteQuaternion(am.GetRot());
                    pw.WriteSingle(_toSendScales[i]);
                    pw.WriteByte(_toSendResStates[i]);
                }
                net.SendUnreliable(PacketType.ActorStateBatch, pw.ToArray(), -1);
            }
        }

        public void ClaimActorOwnership(long hostActorId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || hostActorId <= 0) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt64(hostActorId);
                net.SendReliable(PacketType.ActorClaimOwnership, pw.ToArray(), -1);
            }
        }

        public void SendOwnedActorUpdate(long hostActorId, Vector3 pos, Quaternion rot)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || hostActorId <= 0) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt64(hostActorId);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                net.SendUnreliable(PacketType.ActorClientUpdate, pw.ToArray(), -1);
            }
        }

        public void ReleaseActorOwnership(long hostActorId, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || hostActorId <= 0) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt64(hostActorId);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                pw.WriteVector3(vel);
                net.SendReliable(PacketType.ActorReleaseOwnership, pw.ToArray(), -1);
            }
        }

        public void RequestHostSpawnActor(Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || WorldSyncController.IsApplyingRemote) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;
            if (!WorldSyncController.IsSyncableIdent(ident)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteInt32((int)ident);
                pw.WriteInt32((int)reg);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                pw.WriteVector3(vel);
                net.SendReliable(PacketType.ClientSpawnActorRequest, pw.ToArray(), -1);
            }
        }

        public void RequestBreakCrateOnHost(long hostActorId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || WorldSyncController.IsApplyingRemote || hostActorId <= 0) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt64(hostActorId);
                net.SendReliable(PacketType.ClientBreakCrateRequest, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalActorSpawned(long actorId, Identifiable.Id ident, RegionRegistry.RegionSetId regionSetId, Vector3 pos, Quaternion rot, GameObject go)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || WorldSyncController.IsApplyingRemote) return;

            RegisterHostActor(actorId, go);

            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;
            if (!WorldSyncController.IsSyncableIdent(ident)) return;

            float scale;
            byte resState;
            GetHostActorResourceState(null, go != null ? go.transform : null, out scale, out resState);

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteInt64(actorId);
                pw.WriteInt32((int)ident);
                pw.WriteInt32((int)regionSetId);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                pw.WriteSingle(scale);
                pw.WriteByte(resState);
                net.SendReliable(PacketType.ActorSpawned, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalActorDestroyed(GameObject actorObj)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || WorldSyncController.IsApplyingRemote || actorObj == null) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;

            if (SessionAuthority.IsLocalAuthority)
            {
                long actorId = Identifiable.GetActorId(actorObj);
                if (actorId <= 0) return;
                _hostActorsById.Remove(actorId);
                _lastSentActorStates.Remove(actorId);
                _actorOwners.Remove(actorId);

                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteInt64(actorId);
                    net.SendReliable(PacketType.ActorDestroyed, pw.ToArray(), -1);
                }
            }
            else if (SessionAuthority.IsClientMode)
            {
                long hostActorId;
                if (_instanceIdToHostId.TryGetValue(actorObj.GetInstanceID(), out hostActorId))
                {
                    _instanceIdToHostId.Remove(actorObj.GetInstanceID());
                    _remoteActorsByHostId.Remove(hostActorId);
                    _pendingDestroyIds[hostActorId] = Time.realtimeSinceStartup + 2.5f;
                    using (PacketWriter pw = PacketWriter.Rent())
                    {
                        pw.WriteInt64(hostActorId);
                        net.SendReliable(PacketType.ClientDestroyActorRequest, pw.ToArray(), -1);
                    }
                }
            }
        }

        public bool HandlePacket(PacketType type, int senderPeerId, PacketReader pr)
        {
            switch (type)
            {
                case PacketType.ActorSpawned:
                    if (SessionAuthority.IsClientMode && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        long hostActorId = pr.ReadInt64();
                        Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                        RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        float scale = pr.ReadSingle();
                        byte resState = pr.ReadByte();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            GameObject go = EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                            if (go != null)
                            {
                                PuppetActor puppet = go.GetComponent<PuppetActor>();
                                if (puppet != null) puppet.ApplyRemoteResourceState(resState, scale);
                            }
                        }
                    }
                    return true;

                case PacketType.ActorStateBatch:
                    if (SessionAuthority.IsClientMode && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        ApplyRemoteActorBatch(pr);
                    }
                    return true;

                case PacketType.ActorDestroyed:
                    if (SessionAuthority.IsClientMode && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        DestroyRemoteActor(pr.ReadInt64());
                    }
                    return true;

                case PacketType.ClientSpawnActorRequest:
                    if (SessionAuthority.IsLocalAuthority && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                        RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        Vector3 vel = pr.ReadVector3();
                        if (SessionAuthority.HasAuthorityOver(instId))
                        {
                            SpawnActorFromClientRequest(ident, reg, pos, rot, vel);
                        }
                    }
                    return true;

                case PacketType.ClientDestroyActorRequest:
                    if (SessionAuthority.IsLocalAuthority && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        DestroyAuthoritativeActorOnHost(pr.ReadInt64());
                    }
                    return true;

                case PacketType.ClientBreakCrateRequest:
                    if (SessionAuthority.IsLocalAuthority && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        BreakCrateOnHost(pr.ReadInt64());
                    }
                    return true;

                case PacketType.ActorClaimOwnership:
                    if (SessionAuthority.IsLocalAuthority)
                    {
                        long actorId = pr.ReadInt64();
                        _actorOwners[actorId] = new OwnerRecord { PeerId = senderPeerId, LastHeartbeat = Time.realtimeSinceStartup };
                        DetachHostTreeJoint(FindHostActorById(actorId));
                    }
                    return true;

                case PacketType.ActorClientUpdate:
                    if (SessionAuthority.IsLocalAuthority)
                    {
                        long actorId = pr.ReadInt64();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        ApplyOwnedActorUpdateOnHost(senderPeerId, actorId, pos, rot);
                    }
                    return true;

                case PacketType.ActorReleaseOwnership:
                    if (SessionAuthority.IsLocalAuthority)
                    {
                        long actorId = pr.ReadInt64();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        Vector3 vel = pr.ReadVector3();
                        ReleaseOwnedActorOnHost(senderPeerId, actorId, pos, rot, vel);
                    }
                    return true;
            }
            return false;
        }

        public void ClearLocalSyncableActors()
        {
            if (!WorldSyncController.IsInWorld()) return;
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();

            Identifiable[] allIdents = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            WorldSyncController.BeginApplyingRemote();
            try
            {
                for (int i = 0; i < allIdents.Length; i++)
                {
                    Identifiable idComp = allIdents[i];
                    if (idComp == null || idComp.gameObject == null) continue;
                    if (!WorldSyncController.IsSyncableIdent(idComp.id)) continue;
                    Destroyer.DestroyActor(idComp.gameObject, "SRMP.ClientSnapshotClear", true);
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        public GameObject EnsurePuppetActor(long hostActorId, Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot)
        {
            if (!WorldSyncController.IsInWorld() || GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return null;
            if (IsPendingDestroyOnClient(hostActorId)) return null;

            GameObject existing;
            if (_remoteActorsByHostId.TryGetValue(hostActorId, out existing) && existing != null)
            {
                return existing;
            }

            GameObject prefab = GameContext.Instance.LookupDirector.GetPrefab(ident);
            if (prefab == null) return null;

            reg = SanitizeRegionSet(reg);
            WorldSyncController.BeginApplyingRemote();
            try
            {
                // Unified ActorId: instantiate on client using the exact authoritative hostActorId
                // so GameModel.AllActors() stays consistent across all peers for Host Migration.
                GameObject spawned = null;
                Dictionary<long, ActorModel> all = SceneContext.Instance.GameModel.AllActors();
                if (all != null && all.ContainsKey(hostActorId))
                {
                    GameObject byScan = FindHostActorById(hostActorId);
                    if (byScan != null && Identifiable.GetId(byScan) == ident)
                    {
                        AttachPuppetComponent(hostActorId, byScan, pos, rot);
                        return byScan;
                    }
                    // Collision with an unrelated local actor ID on client: spawn fresh without reusing wrong prefab
                    spawned = SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, rot, false);
                }
                else if (InstantiateActorWithIdMethod != null)
                {
                    spawned = InstantiateActorWithIdMethod.Invoke(
                        SceneContext.Instance.GameModel,
                        new object[] { hostActorId, prefab, reg, pos, rot, false, false }) as GameObject;
                }
                else
                {
                    spawned = SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, rot, false);
                }

                if (spawned != null)
                {
                    AttachPuppetComponent(hostActorId, spawned, pos, rot);
                }
                return spawned;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error instanciando puppet " + ident + " (#" + hostActorId + "): " + ex.Message);
                return null;
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private void ApplyRemoteActorBatch(PacketReader pr)
        {
            if (!WorldSyncController.IsInWorld()) return;
            string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
            int count = pr.ReadInt32();
            bool sameInstance = instId == SessionIdentity.LocalInstanceId;

            for (int i = 0; i < count; i++)
            {
                long hostActorId = pr.ReadInt64();
                Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                Vector3 pos = pr.ReadVector3();
                Quaternion rot = pr.ReadQuaternion();
                float scale = pr.ReadSingle();
                byte resState = pr.ReadByte();

                if (!sameInstance) continue;

                GameObject go = EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                if (go != null)
                {
                    PuppetActor puppet = go.GetComponent<PuppetActor>();
                    if (puppet != null)
                    {
                        if (!puppet.IsLocallyOwned)
                        {
                            puppet.SetTarget(pos, rot);
                        }
                        puppet.ApplyRemoteResourceState(resState, scale);
                    }
                }
            }

            if (_remoteActorsByHostId.Count > 250)
            {
                _cleanupIds.Clear();
                foreach (KeyValuePair<long, GameObject> kv in _remoteActorsByHostId)
                {
                    if (kv.Value == null) _cleanupIds.Add(kv.Key);
                }
                for (int i = 0; i < _cleanupIds.Count; i++)
                {
                    _remoteActorsByHostId.Remove(_cleanupIds[i]);
                }
            }
        }

        private void DestroyRemoteActor(long hostActorId)
        {
            GameObject go;
            if (_remoteActorsByHostId.TryGetValue(hostActorId, out go))
            {
                _remoteActorsByHostId.Remove(hostActorId);
                if (go != null)
                {
                    _instanceIdToHostId.Remove(go.GetInstanceID());
                    WorldSyncController.BeginApplyingRemote();
                    try
                    {
                        Destroyer.DestroyActor(go, "SRMP.RemoteDestroy", true);
                    }
                    finally
                    {
                        WorldSyncController.EndApplyingRemote();
                    }
                }
            }
        }

        private static void SpawnActorFromClientRequest(Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            if (!WorldSyncController.IsInWorld() || GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;
            GameObject prefab = GameContext.Instance.LookupDirector.GetPrefab(ident);
            if (prefab == null) return;

            // Ground-floor safety raycast directly on Host: ensure pos is above terrain/plot colliders
            RaycastHit[] downHits = Physics.RaycastAll(pos + Vector3.up * 1.5f, Vector3.down, 3.0f, ~0, QueryTriggerInteraction.Ignore);
            float highestGroundY = float.MinValue;
            for (int i = 0; i < downHits.Length; i++)
            {
                Collider col = downHits[i].collider;
                if (col == null) continue;
                if (col.GetComponentInParent<Identifiable>() != null) continue;
                if (col.GetComponentInParent<vp_FPController>() != null) continue;
                if (downHits[i].point.y > highestGroundY)
                {
                    highestGroundY = downHits[i].point.y;
                }
            }
            if (highestGroundY > float.MinValue && pos.y < highestGroundY + 0.35f)
            {
                pos.y = highestGroundY + 0.35f;
                if (vel.y < -3.0f) vel.y = 1.0f;
            }
            else if (vel.y < -8.0f)
            {
                vel.y = -8.0f;
            }

            reg = SanitizeRegionSet(reg);
            GameObject spawned = SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, rot, false);
            if (spawned != null)
            {
                Rigidbody rb = spawned.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
                    rb.velocity = vel;
                }
                Plugin.Log.LogInfo(string.Format("[SRMP] ClientSpawn {0} at {1} vel={2} groundY={3}",
                    ident, pos, vel, highestGroundY > float.MinValue ? highestGroundY.ToString("0.00") : "none"));
            }
        }

        private static void DetachHostTreeJoint(GameObject go)
        {
            if (go == null) return;
            ResourceCycle rc = go.GetComponent<ResourceCycle>();
            if (rc != null)
            {
                PuppetActor.DetachResourceFromJoint(rc);
            }
            Rigidbody rb = go.GetComponent<Rigidbody>();
            if (rb != null && rb.isKinematic)
            {
                rb.isKinematic = false;
            }
        }

        private void BreakCrateOnHost(long hostActorId)
        {
            GameObject go = FindHostActorById(hostActorId);
            if (go == null || BreakOpenMethod == null) return;
            BreakOnImpactBase bob = go.GetComponent<BreakOnImpactBase>();
            if (bob == null) bob = go.GetComponentInChildren<BreakOnImpactBase>();
            if (bob == null) return;
            try
            {
                BreakOpenMethod.Invoke(bob, null);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error rompiendo caja #" + hostActorId + " en Host: " + ex.Message);
            }
        }

        private void DestroyAuthoritativeActorOnHost(long hostActorId)
        {
            GameObject go = FindHostActorById(hostActorId);
            if (go != null)
            {
                Destroyer.DestroyActor(go, "SRMP.ClientDestroy", true);
            }
        }

        private void ApplyOwnedActorUpdateOnHost(int senderPeerId, long hostActorId, Vector3 pos, Quaternion rot)
        {
            OwnerRecord rec;
            if (!_actorOwners.TryGetValue(hostActorId, out rec))
            {
                rec = new OwnerRecord { PeerId = senderPeerId, LastHeartbeat = Time.realtimeSinceStartup };
                _actorOwners[hostActorId] = rec;
            }
            else if (rec.PeerId != senderPeerId)
            {
                return;
            }

            rec.LastHeartbeat = Time.realtimeSinceStartup;
            GameObject go = FindHostActorById(hostActorId);
            if (go != null)
            {
                DetachHostTreeJoint(go);
                go.transform.position = pos;
                go.transform.rotation = rot;
                Rigidbody rb = go.GetComponent<Rigidbody>();
                if (rb != null && !rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
        }

        private void ReleaseOwnedActorOnHost(int senderPeerId, long hostActorId, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            OwnerRecord rec;
            if (_actorOwners.TryGetValue(hostActorId, out rec) && rec.PeerId == senderPeerId)
            {
                _actorOwners.Remove(hostActorId);
            }
            GameObject go = FindHostActorById(hostActorId);
            if (go != null)
            {
                go.transform.position = pos;
                go.transform.rotation = rot;
                Rigidbody rb = go.GetComponent<Rigidbody>();
                if (rb != null && !rb.isKinematic)
                {
                    rb.velocity = vel;
                }
            }
        }

        private GameObject FindHostActorById(long hostActorId)
        {
            GameObject go;
            if (_hostActorsById.TryGetValue(hostActorId, out go) && go != null)
            {
                return go;
            }
            RebuildHostActorCacheIfEmpty();
            if (_hostActorsById.TryGetValue(hostActorId, out go) && go != null)
            {
                return go;
            }
            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == null || all[i].gameObject == null) continue;
                long id = SafeGetActorId(all[i]);
                if (id > 0) _hostActorsById[id] = all[i].gameObject;
                if (id == hostActorId) return all[i].gameObject;
            }
            return null;
        }

        private void ExpirePendingDestroys(float now)
        {
            if (_pendingDestroyIds.Count == 0) return;
            _cleanupIds.Clear();
            foreach (KeyValuePair<long, float> kv in _pendingDestroyIds)
            {
                if (now >= kv.Value) _cleanupIds.Add(kv.Key);
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                _pendingDestroyIds.Remove(_cleanupIds[i]);
            }
        }

        private bool IsPendingDestroyOnClient(long hostActorId)
        {
            float exp;
            if (_pendingDestroyIds.TryGetValue(hostActorId, out exp))
            {
                if (Time.realtimeSinceStartup < exp) return true;
                _pendingDestroyIds.Remove(hostActorId);
            }
            return false;
        }

        private void ExpireStaleOwners(float now)
        {
            if (_actorOwners.Count == 0) return;
            _cleanupIds.Clear();
            foreach (KeyValuePair<long, OwnerRecord> kv in _actorOwners)
            {
                if ((now - kv.Value.LastHeartbeat) > 2.0f)
                {
                    _cleanupIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                _actorOwners.Remove(_cleanupIds[i]);
            }
        }

        private static RegionRegistry.RegionSetId SanitizeRegionSet(RegionRegistry.RegionSetId reg)
        {
            if (reg < 0)
            {
                if (SceneContext.Instance != null && SceneContext.Instance.RegionRegistry != null)
                {
                    RegionRegistry.RegionSetId cur = SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId();
                    if (cur >= 0) return cur;
                }
                return RegionRegistry.RegionSetId.HOME;
            }
            return reg;
        }
    }
}
