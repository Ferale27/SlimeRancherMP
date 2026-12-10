using System;
using System.Collections;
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
    /// Synchronizes Mosaic Slime / Mosaic Largo floating explosive glints (GlintController)
    /// across Host and Clients: spawn, phase transitions (SUSPENDED -> READY -> FREE),
    /// explosions (ExplodeOnTouching), water extinguishing (DestroyOnWater / AddLiquid),
    /// initial join snapshots, hibernation visibility, and Host Migration recovery.
    /// </summary>
    public sealed class GlintSyncModule
    {
        private const byte OpSpawnOrPhase = 1;
        private const byte OpExplode = 2;
        private const byte OpDestroy = 3;
        private const byte OpClearSlime = 4;
        private const byte OpSnapshot = 5;
        private const byte OpRequestSnapshot = 6;
        private const byte OpClientWaterDouse = 7;
        private const byte OpStateBatch = 8;

        private const byte DestroyReasonExpired = 0;
        private const byte DestroyReasonWater = 1;

        private const int MaxSnapshotEntriesPerPacket = 120;
        private const int MaxStateEntriesPerUdpBatch = 40;
        private const float StateBatchIntervalSec = 0.066f; // ~15 Hz for moving/pushed glints
        private const float MaxClientFreeGlintAgeSec = 45f;

        // Cached reflection members for private GlintController internals
        private static readonly FieldInfo GlintCtrlGlintsField = AccessTools.Field(typeof(GlintController), "glints");
        private static readonly FieldInfo GlintCtrlSuspendedPrefabField = AccessTools.Field(typeof(GlintController), "suspendedGlintPrefab");
        private static readonly FieldInfo GlintCtrlReadyPrefabField = AccessTools.Field(typeof(GlintController), "readyGlintPrefab");
        private static readonly FieldInfo GlintCtrlFreePrefabField = AccessTools.Field(typeof(GlintController), "freeGlintPrefab");
        private static readonly MethodInfo GlintCtrlDestroyAllMethod = AccessTools.Method(typeof(GlintController), "DestroyAllGlints");

        private static readonly Type GlintEntryType = AccessTools.Inner(typeof(GlintController), "Glint");
        private static readonly FieldInfo GlintEntryGameObjectField = GlintEntryType != null ? AccessTools.Field(GlintEntryType, "gameObject") : null;
        private static readonly FieldInfo GlintEntryPhaseField = GlintEntryType != null ? AccessTools.Field(GlintEntryType, "phase") : null;

        private static readonly FieldInfo ActorModelTransformField = AccessTools.Field(typeof(ActorModel), "transform");

        private sealed class HostGlintRecord
        {
            public int GlintId;
            public long HostActorId;
            public byte Phase;
            public GameObject Go;
            public GlintController Controller;
            public Vector3 LastSentPos;
            public Quaternion LastSentRot;
            public bool NeedsFinalSettleSend;
            public float LastMovedTime;
        }

        private sealed class ClientGlintRecord
        {
            public int GlintId;
            public long HostActorId;
            public byte Phase;
            public GameObject Go;
            public Rigidbody Rb;
            public bool SavedPhysicsDefaults;
            public bool DefaultUseGravity;
            public RigidbodyConstraints DefaultConstraints;
            public Vector3 TargetPos;
            public Quaternion TargetRot;
            public bool HasTarget;
            public float PhaseTimestamp;
            public Recycler.RecycleEvent RecycleHandler;
        }

        // Host-side state
        private int _nextGlintId = 1;
        private int _hostInChangePhaseDepth;
        private int _hostInDestroyAllDepth;
        private readonly Dictionary<int, HostGlintRecord> _hostGlintsById = new Dictionary<int, HostGlintRecord>();
        private readonly Dictionary<int, HostGlintRecord> _hostGlintsByGoInstanceId = new Dictionary<int, HostGlintRecord>();

        // Client-side state
        private bool _allowClientGlintExplode;
        private bool _allowClientGlintWaterDestroy;
        private readonly Dictionary<int, ClientGlintRecord> _clientGlintsById = new Dictionary<int, ClientGlintRecord>();
        private readonly Dictionary<int, ClientGlintRecord> _clientGlintsByGoInstanceId = new Dictionary<int, ClientGlintRecord>();

        // Scratch lists for allocation-free sync and cleanup
        private readonly List<int> _cleanupIds = new List<int>(32);
        private readonly List<HostGlintRecord> _movedHostGlintsBuffer = new List<HostGlintRecord>(32);
        private float _nextStateBatchTime;
        private float _nextCleanupTime;

        public bool IsAllowingClientGlintExplode { get { return _allowClientGlintExplode; } }
        public bool IsAllowingClientGlintWaterDestroy { get { return _allowClientGlintWaterDestroy; } }

        public bool IsSyncedClientGlint(GameObject go)
        {
            if (go == null) return false;
            return _clientGlintsByGoInstanceId.ContainsKey(go.GetInstanceID());
        }

        public static GameObject GetGlintEntryGameObject(object glintEntry)
        {
            if (glintEntry == null || GlintEntryGameObjectField == null) return null;
            return GlintEntryGameObjectField.GetValue(glintEntry) as GameObject;
        }

        public void Reset()
        {
            RecycleAllClientGlints();
            _hostGlintsById.Clear();
            _hostGlintsByGoInstanceId.Clear();
            _clientGlintsById.Clear();
            _clientGlintsByGoInstanceId.Clear();
            _cleanupIds.Clear();
            _movedHostGlintsBuffer.Clear();
            _hostInChangePhaseDepth = 0;
            _hostInDestroyAllDepth = 0;
            _allowClientGlintExplode = false;
            _allowClientGlintWaterDestroy = false;
            _nextGlintId = 1;
            _nextStateBatchTime = 0f;
            _nextCleanupTime = 0f;
        }

        public void PromoteClientToAuthority()
        {
            // Cleanly recycle all remote mirror glints; native GlintController instances remain
            // registered in ActorRegistry and immediately resume authoritative Host simulation.
            RecycleAllClientGlints();
            _clientGlintsById.Clear();
            _clientGlintsByGoInstanceId.Clear();
            _hostGlintsById.Clear();
            _hostGlintsByGoInstanceId.Clear();
            _movedHostGlintsBuffer.Clear();
            _hostInChangePhaseDepth = 0;
            _hostInDestroyAllDepth = 0;
            _allowClientGlintExplode = false;
            _allowClientGlintWaterDestroy = false;
            _nextStateBatchTime = 0f;
        }

        public void Tick(float now)
        {
            if (SessionAuthority.IsClientMode)
            {
                TickClientGlints(Time.deltaTime);
            }
            else if (SessionAuthority.IsLocalAuthority)
            {
                if (now >= _nextStateBatchTime)
                {
                    _nextStateBatchTime = now + StateBatchIntervalSec;
                    SendMovedHostGlintsBatch(now);
                }
            }

            if (now < _nextCleanupTime) return;
            _nextCleanupTime = now + 4.0f;

            if (SessionAuthority.IsLocalAuthority)
            {
                PruneStaleHostGlints();
            }
            else if (SessionAuthority.IsClientMode)
            {
                PruneStaleClientGlints(now);
            }
        }

        private static bool HasRemotePeers()
        {
            NetworkManager net = NetworkManager.Instance;
            return net != null && net.PlayerCount > 1;
        }

        private static bool IsActorSyncEnabled()
        {
            return Plugin.Instance != null && Plugin.Instance.SyncActors.Value;
        }

        // =========================================================================
        // HOST-SIDE AUTHORITATIVE HOOKS
        // =========================================================================

        public GameObject OnHostChangePhasePre(GlintController ctrl, object glintEntry)
        {
            if (!SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled() || ctrl == null) return null;
            _hostInChangePhaseDepth++;
            return GetGlintEntryGameObject(glintEntry);
        }

        public static byte GetGlintEntryPhase(object glintEntry)
        {
            if (glintEntry == null || GlintEntryPhaseField == null) return 0;
            try
            {
                return (byte)Convert.ToInt32(GlintEntryPhaseField.GetValue(glintEntry));
            }
            catch
            {
                return 0;
            }
        }

        public void OnHostChangePhasePost(GlintController ctrl, object glintEntry, GameObject oldGo)
        {
            if (_hostInChangePhaseDepth > 0) _hostInChangePhaseDepth--;
            if (!SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled() || ctrl == null) return;

            GameObject newGo = GetGlintEntryGameObject(glintEntry);
            if (newGo == null) return;

            byte newPhase = GetGlintEntryPhase(glintEntry);

            long hostActorId = ActorSyncModule.SafeGetActorId(ctrl.gameObject);
            HostGlintRecord rec = null;

            if (oldGo != null)
            {
                int oldInstId = oldGo.GetInstanceID();
                if (_hostGlintsByGoInstanceId.TryGetValue(oldInstId, out rec))
                {
                    _hostGlintsByGoInstanceId.Remove(oldInstId);
                }
            }

            if (rec == null)
            {
                rec = new HostGlintRecord();
                rec.GlintId = _nextGlintId++;
                _hostGlintsById[rec.GlintId] = rec;
            }

            rec.HostActorId = hostActorId;
            rec.Phase = newPhase;
            rec.Go = newGo;
            rec.Controller = ctrl;
            rec.LastSentPos = newGo.transform.position;
            rec.LastSentRot = newGo.transform.rotation;
            rec.NeedsFinalSettleSend = false;
            _hostGlintsByGoInstanceId[newGo.GetInstanceID()] = rec;

            if (!HasRemotePeers()) return;

            BroadcastSpawnOrPhase(rec.GlintId, rec.HostActorId, rec.Phase, rec.LastSentPos, rec.LastSentRot, -1);
        }

        public void OnHostExplode(GameObject glintGo)
        {
            if (!SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled() || glintGo == null) return;

            HostGlintRecord rec;
            int instId = glintGo.GetInstanceID();
            if (!_hostGlintsByGoInstanceId.TryGetValue(instId, out rec)) return;

            _hostGlintsByGoInstanceId.Remove(instId);
            _hostGlintsById.Remove(rec.GlintId);

            if (!HasRemotePeers()) return;

            NetworkManager net = NetworkManager.Instance;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteByte(OpExplode);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteInt32(rec.GlintId);
                pw.WriteInt64(rec.HostActorId);
                pw.WriteVector3(glintGo.transform.position);
                pw.WriteQuaternion(glintGo.transform.rotation);
                net.SendReliable(PacketType.GlintSync, pw.ToArray(), -1);
            }
        }

        public void OnHostWaterDestroy(GameObject glintGo)
        {
            if (!SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled() || glintGo == null) return;

            HostGlintRecord rec;
            int instId = glintGo.GetInstanceID();
            if (!_hostGlintsByGoInstanceId.TryGetValue(instId, out rec)) return;

            _hostGlintsByGoInstanceId.Remove(instId);
            _hostGlintsById.Remove(rec.GlintId);

            if (!HasRemotePeers()) return;

            BroadcastDestroy(rec.GlintId, DestroyReasonWater);
        }

        public void OnHostDestroyAllPre(GlintController ctrl)
        {
            if (!SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled() || ctrl == null) return;
            _hostInDestroyAllDepth++;

            long hostActorId = ActorSyncModule.SafeGetActorId(ctrl.gameObject);
            bool removedAny = false;

            _cleanupIds.Clear();
            foreach (KeyValuePair<int, HostGlintRecord> kv in _hostGlintsById)
            {
                HostGlintRecord rec = kv.Value;
                if (rec == null) continue;
                if (rec.Controller == ctrl || (hostActorId > 0 && rec.HostActorId == hostActorId))
                {
                    _cleanupIds.Add(kv.Key);
                }
            }

            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                HostGlintRecord rec;
                if (_hostGlintsById.TryGetValue(_cleanupIds[i], out rec))
                {
                    if (rec.Go != null)
                    {
                        _hostGlintsByGoInstanceId.Remove(rec.Go.GetInstanceID());
                    }
                    _hostGlintsById.Remove(_cleanupIds[i]);
                    removedAny = true;
                }
            }
            _cleanupIds.Clear();

            if (hostActorId > 0 && removedAny && HasRemotePeers())
            {
                NetworkManager net = NetworkManager.Instance;
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteByte(OpClearSlime);
                    pw.WriteString(SessionIdentity.LocalInstanceId);
                    pw.WriteInt64(hostActorId);
                    net.SendReliable(PacketType.GlintSync, pw.ToArray(), -1);
                }
            }
        }

        public void OnHostDestroyAllPost()
        {
            if (_hostInDestroyAllDepth > 0) _hostInDestroyAllDepth--;
        }

        public void OnHostBeforeRecycle(GameObject glintGo)
        {
            if (!SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled() || glintGo == null) return;
            if (_hostInChangePhaseDepth > 0 || _hostInDestroyAllDepth > 0) return;

            HostGlintRecord rec;
            int instId = glintGo.GetInstanceID();
            if (!_hostGlintsByGoInstanceId.TryGetValue(instId, out rec)) return;

            _hostGlintsByGoInstanceId.Remove(instId);
            _hostGlintsById.Remove(rec.GlintId);

            if (!HasRemotePeers()) return;

            BroadcastDestroy(rec.GlintId, DestroyReasonExpired);
        }

        private void BroadcastSpawnOrPhase(int glintId, long hostActorId, byte phase, Vector3 pos, Quaternion rot, int targetPeerId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteByte(OpSpawnOrPhase);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteInt32(glintId);
                pw.WriteInt64(hostActorId);
                pw.WriteByte(phase);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                net.SendReliable(PacketType.GlintSync, pw.ToArray(), targetPeerId);
            }
        }

        private void BroadcastDestroy(int glintId, byte reason)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteByte(OpDestroy);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteInt32(glintId);
                pw.WriteByte(reason);
                net.SendReliable(PacketType.GlintSync, pw.ToArray(), -1);
            }
        }

        /// <summary>
        /// Captures any glints that were already spawned before the multiplayer session started,
        /// then sends a complete snapshot of active glints to the requesting client peer.
        /// </summary>
        private void SendSnapshotToPeer(int peerId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || !IsActorSyncEnabled()) return;

            EnsureExistingHostGlintsTracked();
            PruneStaleHostGlints();

            if (_hostGlintsById.Count == 0) return;

            List<HostGlintRecord> snapshot = new List<HostGlintRecord>(_hostGlintsById.Count);
            foreach (KeyValuePair<int, HostGlintRecord> kv in _hostGlintsById)
            {
                HostGlintRecord rec = kv.Value;
                if (rec == null || rec.Go == null) continue;
                snapshot.Add(rec);
            }

            int idx = 0;
            while (idx < snapshot.Count)
            {
                int batchCount = Math.Min(MaxSnapshotEntriesPerPacket, snapshot.Count - idx);
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteByte(OpSnapshot);
                    pw.WriteString(SessionIdentity.LocalInstanceId);
                    pw.WriteInt32(batchCount);
                    for (int i = 0; i < batchCount; i++)
                    {
                        HostGlintRecord rec = snapshot[idx + i];
                        pw.WriteInt32(rec.GlintId);
                        pw.WriteInt64(rec.HostActorId);
                        pw.WriteByte(rec.Phase);
                        pw.WriteVector3(rec.Go.transform.position);
                        pw.WriteQuaternion(rec.Go.transform.rotation);
                    }
                    net.SendReliable(PacketType.GlintSync, pw.ToArray(), peerId);
                }
                idx += batchCount;
            }
        }

        private void EnsureExistingHostGlintsTracked()
        {
            if (SceneContext.Instance == null || SceneContext.Instance.GameModel == null) return;
            if (GlintCtrlGlintsField == null || GlintEntryGameObjectField == null || GlintEntryPhaseField == null || ActorModelTransformField == null) return;

            Dictionary<long, ActorModel> allActors = SceneContext.Instance.GameModel.AllActors();
            if (allActors == null) return;

            foreach (KeyValuePair<long, ActorModel> kv in allActors)
            {
                ActorModel am = kv.Value;
                if (am == null || !Identifiable.IsSlime(am.ident)) continue;
                Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                if (tr == null || tr.gameObject == null) continue;

                GlintController ctrl = tr.gameObject.GetComponent<GlintController>();
                if (ctrl == null) continue;

                IList glintsList = GlintCtrlGlintsField.GetValue(ctrl) as IList;
                if (glintsList == null || glintsList.Count == 0) continue;

                for (int i = 0; i < glintsList.Count; i++)
                {
                    object entry = glintsList[i];
                    if (entry == null) continue;
                    GameObject go = GlintEntryGameObjectField.GetValue(entry) as GameObject;
                    if (go == null) continue;

                    int instId = go.GetInstanceID();
                    if (_hostGlintsByGoInstanceId.ContainsKey(instId)) continue;

                    byte phase = 0;
                    try { phase = (byte)Convert.ToInt32(GlintEntryPhaseField.GetValue(entry)); } catch { }

                    HostGlintRecord rec = new HostGlintRecord();
                    rec.GlintId = _nextGlintId++;
                    rec.HostActorId = am.actorId;
                    rec.Phase = phase;
                    rec.Go = go;
                    rec.Controller = ctrl;
                    rec.LastSentPos = go.transform.position;
                    rec.LastSentRot = go.transform.rotation;
                    rec.NeedsFinalSettleSend = false;
                    _hostGlintsById[rec.GlintId] = rec;
                    _hostGlintsByGoInstanceId[instId] = rec;
                }
            }
        }

        private void SendMovedHostGlintsBatch(float now)
        {
            if (!IsActorSyncEnabled() || !HasRemotePeers() || _hostGlintsById.Count == 0) return;

            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            _movedHostGlintsBuffer.Clear();
            foreach (KeyValuePair<int, HostGlintRecord> kv in _hostGlintsById)
            {
                HostGlintRecord rec = kv.Value;
                if (rec == null || rec.Go == null || !rec.Go.activeInHierarchy) continue;

                Transform tr = rec.Go.transform;
                Vector3 pos = tr.position;
                Quaternion rot = tr.rotation;
                bool moved = (pos - rec.LastSentPos).sqrMagnitude > 0.0004f
                    || Quaternion.Angle(rot, rec.LastSentRot) > 3f;

                if (moved)
                {
                    rec.LastSentPos = pos;
                    rec.LastSentRot = rot;
                    rec.NeedsFinalSettleSend = true;
                    rec.LastMovedTime = now;
                    _movedHostGlintsBuffer.Add(rec);
                }
                else if (rec.NeedsFinalSettleSend && (now - rec.LastMovedTime) >= 0.15f)
                {
                    rec.LastSentPos = pos;
                    rec.LastSentRot = rot;
                    rec.NeedsFinalSettleSend = false;
                    _movedHostGlintsBuffer.Add(rec);
                }
            }

            if (_movedHostGlintsBuffer.Count == 0) return;

            int idx = 0;
            while (idx < _movedHostGlintsBuffer.Count)
            {
                int batchCount = Math.Min(MaxStateEntriesPerUdpBatch, _movedHostGlintsBuffer.Count - idx);
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteByte(OpStateBatch);
                    pw.WriteString(SessionIdentity.LocalInstanceId);
                    pw.WriteUInt16((ushort)batchCount);
                    for (int i = 0; i < batchCount; i++)
                    {
                        HostGlintRecord rec = _movedHostGlintsBuffer[idx + i];
                        pw.WriteInt32(rec.GlintId);
                        pw.WriteVector3(rec.LastSentPos);
                        pw.WriteCompressedQuaternion(rec.LastSentRot);
                    }
                    net.SendUnreliable(PacketType.GlintSync, pw.ToArray(), -1);
                }
                idx += batchCount;
            }
            _movedHostGlintsBuffer.Clear();
        }

        private void PruneStaleHostGlints()
        {
            if (_hostGlintsById.Count == 0) return;
            _cleanupIds.Clear();
            foreach (KeyValuePair<int, HostGlintRecord> kv in _hostGlintsById)
            {
                HostGlintRecord rec = kv.Value;
                if (rec == null || rec.Go == null)
                {
                    _cleanupIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                _hostGlintsById.Remove(_cleanupIds[i]);
            }
            _cleanupIds.Clear();

            if (_hostGlintsByGoInstanceId.Count > _hostGlintsById.Count)
            {
                foreach (KeyValuePair<int, HostGlintRecord> kv in _hostGlintsByGoInstanceId)
                {
                    if (kv.Value == null || kv.Value.Go == null || !_hostGlintsById.ContainsKey(kv.Value.GlintId))
                    {
                        _cleanupIds.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _cleanupIds.Count; i++)
                {
                    _hostGlintsByGoInstanceId.Remove(_cleanupIds[i]);
                }
                _cleanupIds.Clear();
            }
        }

        // =========================================================================
        // CLIENT-SIDE MIRRORING & INTERACTION
        // =========================================================================

        public void RequestSnapshotFromHost()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || !IsActorSyncEnabled()) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteByte(OpRequestSnapshot);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                net.SendReliable(PacketType.GlintSync, pw.ToArray(), -1);
            }
        }

        public void OnClientSlimeActiveChanged(GlintController ctrl, bool active)
        {
            if (!SessionAuthority.IsClientMode || !IsActorSyncEnabled() || ctrl == null) return;
            long hostActorId = GetClientHostActorId(ctrl.gameObject);
            if (hostActorId <= 0) return;

            foreach (KeyValuePair<int, ClientGlintRecord> kv in _clientGlintsById)
            {
                ClientGlintRecord rec = kv.Value;
                if (rec != null && rec.HostActorId == hostActorId && rec.Go != null)
                {
                    if (rec.Go.activeSelf != active)
                    {
                        rec.Go.SetActive(active);
                    }
                }
            }
        }

        public void OnClientSlimeDestroyed(GlintController ctrl)
        {
            if (!SessionAuthority.IsClientMode || ctrl == null) return;
            long hostActorId = GetClientHostActorId(ctrl.gameObject);
            if (hostActorId <= 0) return;
            ClearClientSlimeGlints(hostActorId);
        }

        public void OnClientSlimeWatered(GlintController ctrl)
        {
            if (!SessionAuthority.IsClientMode || !IsActorSyncEnabled() || ctrl == null) return;
            long hostActorId = GetClientHostActorId(ctrl.gameObject);
            if (hostActorId <= 0) return;

            ClearClientSlimeGlints(hostActorId);
            SendClientWaterDouse(hostActorId, 0);
        }

        public void OnClientGlintWatered(GameObject glintGo)
        {
            if (!SessionAuthority.IsClientMode || !IsActorSyncEnabled() || glintGo == null) return;

            ClientGlintRecord rec;
            if (!_clientGlintsByGoInstanceId.TryGetValue(glintGo.GetInstanceID(), out rec)) return;

            SendClientWaterDouse(rec.HostActorId, rec.GlintId);
            // Allow local DestroyWithFX to play water steam FX & recycle cleanly; recycle callback removes rec.
        }

        private void SendClientWaterDouse(long hostActorId, int glintId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteByte(OpClientWaterDouse);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteInt64(hostActorId);
                pw.WriteInt32(glintId);
                net.SendReliable(PacketType.GlintSync, pw.ToArray(), -1);
            }
        }

        private static long GetClientHostActorId(GameObject go)
        {
            if (go == null) return 0;
            PuppetActor puppet = go.GetComponent<PuppetActor>();
            if (puppet != null && puppet.HostActorId > 0) return puppet.HostActorId;
            if (WorldSyncController.Instance != null)
            {
                return WorldSyncController.Instance.GetMappedHostActorId(go);
            }
            return 0;
        }

        private GameObject ResolveGlintPrefab(ActorSyncModule actors, long hostActorId, byte phase, out GameObject slimeGo)
        {
            slimeGo = (actors != null && hostActorId > 0) ? actors.GetRemoteActorByHostId(hostActorId) : null;
            if (slimeGo != null)
            {
                GlintController ctrl = slimeGo.GetComponent<GlintController>();
                if (ctrl != null)
                {
                    GameObject fromCtrl = ReadGlintPrefabFromController(ctrl, phase);
                    if (fromCtrl != null) return fromCtrl;
                }

                SlimeAppearanceApplicator app = slimeGo.GetComponent<SlimeAppearanceApplicator>();
                if (app != null && app.Appearance != null && app.Appearance.GlintAppearance != null)
                {
                    GameObject fromApp = PickGlintPrefab(app.Appearance.GlintAppearance, phase);
                    if (fromApp != null) return fromApp;
                }
            }

            if (SceneContext.Instance != null && SceneContext.Instance.SlimeAppearanceDirector != null)
            {
                SlimeAppearance mosaicApp = SceneContext.Instance.SlimeAppearanceDirector.GetChosenSlimeAppearance(Identifiable.Id.MOSAIC_SLIME);
                if (mosaicApp != null && mosaicApp.GlintAppearance != null)
                {
                    return PickGlintPrefab(mosaicApp.GlintAppearance, phase);
                }
            }
            return null;
        }

        private static GameObject ReadGlintPrefabFromController(GlintController ctrl, byte phase)
        {
            FieldInfo f = phase == 0 ? GlintCtrlSuspendedPrefabField : (phase == 1 ? GlintCtrlReadyPrefabField : GlintCtrlFreePrefabField);
            return f != null ? (f.GetValue(ctrl) as GameObject) : null;
        }

        private static GameObject PickGlintPrefab(GlintAppearance ga, byte phase)
        {
            if (ga == null) return null;
            if (phase == 0) return ga.suspendedGlintPrefab;
            if (phase == 1) return ga.readyGlintPrefab;
            return ga.freeGlintPrefab;
        }

        private static void LockClientGlintPhysics(ClientGlintRecord rec, GameObject go)
        {
            if (rec == null || go == null) return;
            Rigidbody rb = go.GetComponent<Rigidbody>();
            rec.Rb = rb;
            if (rb != null)
            {
                if (!rec.SavedPhysicsDefaults)
                {
                    rec.DefaultUseGravity = rb.useGravity;
                    rec.DefaultConstraints = rb.constraints;
                    rec.SavedPhysicsDefaults = true;
                }
                if (!rb.isKinematic)
                {
                    rb.useGravity = false;
                    rb.constraints = RigidbodyConstraints.FreezeAll;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
        }

        private static void RestoreClientGlintPhysics(ClientGlintRecord rec, GameObject go)
        {
            if (rec == null) return;
            Rigidbody rb = rec.Rb != null ? rec.Rb : (go != null ? go.GetComponent<Rigidbody>() : null);
            if (rb != null && rec.SavedPhysicsDefaults)
            {
                rb.useGravity = rec.DefaultUseGravity;
                rb.constraints = rec.DefaultConstraints;
            }
            rec.Rb = null;
            rec.SavedPhysicsDefaults = false;
        }

        private void TickClientGlints(float dt)
        {
            if (_clientGlintsById.Count == 0 || !IsActorSyncEnabled()) return;

            float t = Mathf.Clamp01(dt * 18f);
            foreach (KeyValuePair<int, ClientGlintRecord> kv in _clientGlintsById)
            {
                ClientGlintRecord rec = kv.Value;
                if (rec == null || rec.Go == null || !rec.HasTarget || !rec.Go.activeInHierarchy) continue;

                if (rec.Rb != null && !rec.Rb.isKinematic)
                {
                    if (rec.Rb.useGravity) rec.Rb.useGravity = false;
                    if (rec.Rb.constraints != RigidbodyConstraints.FreezeAll) rec.Rb.constraints = RigidbodyConstraints.FreezeAll;
                    rec.Rb.velocity = Vector3.zero;
                    rec.Rb.angularVelocity = Vector3.zero;
                }

                Transform tr = rec.Go.transform;
                float sqrDist = (tr.position - rec.TargetPos).sqrMagnitude;
                if (sqrDist > 144f)
                {
                    tr.position = rec.TargetPos;
                }
                else if (sqrDist > 0.000001f)
                {
                    tr.position = Vector3.Lerp(tr.position, rec.TargetPos, t);
                }

                if (Quaternion.Angle(tr.rotation, rec.TargetRot) > 0.1f)
                {
                    tr.rotation = Quaternion.Slerp(tr.rotation, rec.TargetRot, t);
                }
            }
        }

        private GameObject InstantiateClientGlint(GameObject prefab, Vector3 pos, Quaternion rot, ClientGlintRecord rec)
        {
            if (prefab == null || SceneContext.Instance == null) return null;

            GameObject go = SRBehaviour.InstantiatePooledDynamic(prefab, pos, rot);
            if (go == null) return null;

            LockClientGlintPhysics(rec, go);

            Recycler recycler = go.GetComponent<Recycler>();
            if (recycler != null)
            {
                recycler.pool = SceneContext.Instance.fxPool;
                int capturedGlintId = rec.GlintId;
                Recycler.RecycleEvent handler = null;
                handler = delegate(GameObject recycledGo)
                {
                    if (recycledGo != null)
                    {
                        Recycler r = recycledGo.GetComponent<Recycler>();
                        if (r != null && handler != null)
                        {
                            r.OnBeforeRecycle = (Recycler.RecycleEvent)Delegate.Remove(r.OnBeforeRecycle, handler);
                        }
                        _clientGlintsByGoInstanceId.Remove(recycledGo.GetInstanceID());
                    }
                    ClientGlintRecord cur;
                    if (_clientGlintsById.TryGetValue(capturedGlintId, out cur) && cur != null && cur.Go == recycledGo)
                    {
                        RestoreClientGlintPhysics(cur, recycledGo);
                        cur.Go = null;
                        cur.RecycleHandler = null;
                        _clientGlintsById.Remove(capturedGlintId);
                    }
                };
                rec.RecycleHandler = handler;
                recycler.OnBeforeRecycle = (Recycler.RecycleEvent)Delegate.Combine(recycler.OnBeforeRecycle, handler);
            }

            return go;
        }

        private void RecycleClientGlint(ClientGlintRecord rec, bool withWaterFx)
        {
            if (rec == null) return;
            GameObject go = rec.Go;
            rec.Go = null;

            if (go != null)
            {
                RestoreClientGlintPhysics(rec, go);
                _clientGlintsByGoInstanceId.Remove(go.GetInstanceID());
                if (rec.RecycleHandler != null)
                {
                    Recycler r = go.GetComponent<Recycler>();
                    if (r != null)
                    {
                        r.OnBeforeRecycle = (Recycler.RecycleEvent)Delegate.Remove(r.OnBeforeRecycle, rec.RecycleHandler);
                    }
                    rec.RecycleHandler = null;
                }

                if (withWaterFx)
                {
                    DestroyOnWater dow = go.GetComponent<DestroyOnWater>();
                    if (dow != null)
                    {
                        _allowClientGlintWaterDestroy = true;
                        try
                        {
                            dow.AddLiquid(Identifiable.Id.WATER_LIQUID, 1f);
                        }
                        finally
                        {
                            _allowClientGlintWaterDestroy = false;
                        }
                        return;
                    }
                }

                SRBehaviour.RequestDestroy(go, "SRMP.GlintSync");
            }
        }

        private void RecycleAllClientGlints()
        {
            if (_clientGlintsById.Count == 0) return;
            _cleanupIds.Clear();
            foreach (int id in _clientGlintsById.Keys)
            {
                _cleanupIds.Add(id);
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                ClientGlintRecord rec;
                if (_clientGlintsById.TryGetValue(_cleanupIds[i], out rec))
                {
                    _clientGlintsById.Remove(_cleanupIds[i]);
                    RecycleClientGlint(rec, false);
                }
            }
            _cleanupIds.Clear();
            _clientGlintsByGoInstanceId.Clear();
        }

        private void ApplyRemoteSpawnOrPhase(ActorSyncModule actors, int glintId, long hostActorId, byte phase, Vector3 pos, Quaternion rot)
        {
            GameObject slimeGo;
            GameObject prefab = ResolveGlintPrefab(actors, hostActorId, phase, out slimeGo);
            if (prefab == null) return;

            ClientGlintRecord rec;
            if (_clientGlintsById.TryGetValue(glintId, out rec) && rec != null)
            {
                // If already at the same phase and object exists, just snap transform & target
                if (rec.Phase == phase && rec.Go != null)
                {
                    rec.TargetPos = pos;
                    rec.TargetRot = rot;
                    rec.HasTarget = true;
                    rec.Go.transform.position = pos;
                    rec.Go.transform.rotation = rot;
                    return;
                }
                RecycleClientGlint(rec, false);
            }
            else
            {
                rec = new ClientGlintRecord();
                rec.GlintId = glintId;
                _clientGlintsById[glintId] = rec;
            }

            rec.HostActorId = hostActorId;
            rec.Phase = phase;
            rec.PhaseTimestamp = Time.realtimeSinceStartup;
            rec.TargetPos = pos;
            rec.TargetRot = rot;
            rec.HasTarget = true;

            GameObject go = InstantiateClientGlint(prefab, pos, rot, rec);
            if (go == null)
            {
                _clientGlintsById.Remove(glintId);
                return;
            }

            rec.Go = go;
            _clientGlintsByGoInstanceId[go.GetInstanceID()] = rec;

            // Match parent slime's region visibility (hibernated slimes keep glints hidden until woken)
            if (slimeGo != null && !slimeGo.activeInHierarchy)
            {
                go.SetActive(false);
            }
        }

        private void ApplyRemoteExplode(ActorSyncModule actors, int glintId, long hostActorId, Vector3 pos, Quaternion rot)
        {
            ClientGlintRecord rec;
            GameObject go = null;
            if (_clientGlintsById.TryGetValue(glintId, out rec) && rec != null)
            {
                _clientGlintsById.Remove(glintId);
                go = rec.Go;
                rec.Go = null;
                if (go != null)
                {
                    RestoreClientGlintPhysics(rec, go);
                    _clientGlintsByGoInstanceId.Remove(go.GetInstanceID());
                    if (rec.RecycleHandler != null)
                    {
                        Recycler r = go.GetComponent<Recycler>();
                        if (r != null)
                        {
                            r.OnBeforeRecycle = (Recycler.RecycleEvent)Delegate.Remove(r.OnBeforeRecycle, rec.RecycleHandler);
                        }
                        rec.RecycleHandler = null;
                    }
                }
            }

            // If Client didn't have the FREE glint instantiated yet (or it was still in READY phase),
            // spawn a pooled FREE glint at the explosion spot if reasonably near the local player.
            ExplodeOnTouching explodeComp = go != null ? go.GetComponent<ExplodeOnTouching>() : null;
            if (explodeComp == null)
            {
                if (go != null)
                {
                    SRBehaviour.RequestDestroy(go, "SRMP.GlintSync.ExplodeReplace");
                    go = null;
                }

                if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
                {
                    float sqrDist = (SceneContext.Instance.Player.transform.position - pos).sqrMagnitude;
                    if (sqrDist > 110f * 110f) return;
                }

                GameObject slimeGo;
                GameObject freePrefab = ResolveGlintPrefab(actors, hostActorId, 2, out slimeGo);
                if (freePrefab == null) return;

                go = SRBehaviour.InstantiatePooledDynamic(freePrefab, pos, rot);
                if (go == null) return;
                Recycler r = go.GetComponent<Recycler>();
                if (r != null && SceneContext.Instance != null)
                {
                    r.pool = SceneContext.Instance.fxPool;
                }
                explodeComp = go.GetComponent<ExplodeOnTouching>();
            }
            else
            {
                if (!go.activeSelf) go.SetActive(true);
                go.transform.position = pos;
                go.transform.rotation = rot;
            }

            if (explodeComp != null)
            {
                _allowClientGlintExplode = true;
                try
                {
                    explodeComp.Explode();
                }
                finally
                {
                    _allowClientGlintExplode = false;
                }
            }
            else if (go != null)
            {
                SRBehaviour.RequestDestroy(go, "SRMP.GlintSync.NoExplodeComp");
            }
        }

        private void ApplyRemoteDestroy(int glintId, byte reason)
        {
            ClientGlintRecord rec;
            if (!_clientGlintsById.TryGetValue(glintId, out rec) || rec == null) return;
            _clientGlintsById.Remove(glintId);
            RecycleClientGlint(rec, reason == DestroyReasonWater);
        }

        private void ClearClientSlimeGlints(long hostActorId)
        {
            if (hostActorId <= 0 || _clientGlintsById.Count == 0) return;

            _cleanupIds.Clear();
            foreach (KeyValuePair<int, ClientGlintRecord> kv in _clientGlintsById)
            {
                if (kv.Value != null && kv.Value.HostActorId == hostActorId)
                {
                    _cleanupIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                ClientGlintRecord rec;
                if (_clientGlintsById.TryGetValue(_cleanupIds[i], out rec))
                {
                    _clientGlintsById.Remove(_cleanupIds[i]);
                    RecycleClientGlint(rec, false);
                }
            }
            _cleanupIds.Clear();
        }

        private void PruneStaleClientGlints(float now)
        {
            if (_clientGlintsById.Count == 0) return;
            _cleanupIds.Clear();
            foreach (KeyValuePair<int, ClientGlintRecord> kv in _clientGlintsById)
            {
                ClientGlintRecord rec = kv.Value;
                if (rec == null || rec.Go == null || (rec.Phase == 2 && (now - rec.PhaseTimestamp) > MaxClientFreeGlintAgeSec))
                {
                    _cleanupIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < _cleanupIds.Count; i++)
            {
                ClientGlintRecord rec;
                if (_clientGlintsById.TryGetValue(_cleanupIds[i], out rec))
                {
                    _clientGlintsById.Remove(_cleanupIds[i]);
                    RecycleClientGlint(rec, false);
                }
            }
            _cleanupIds.Clear();
        }

        private void HandleClientWaterDouseOnHost(ActorSyncModule actors, long hostActorId, int glintId)
        {
            if (glintId > 0)
            {
                HostGlintRecord rec;
                if (_hostGlintsById.TryGetValue(glintId, out rec) && rec != null && rec.Go != null)
                {
                    DestroyOnWater dow = rec.Go.GetComponent<DestroyOnWater>();
                    if (dow != null)
                    {
                        // Triggers our Host DestroyOnWater prefix -> broadcasts OpDestroy(Water) to all clients
                        dow.AddLiquid(Identifiable.Id.WATER_LIQUID, 1f);
                    }
                    else
                    {
                        SRBehaviour.RequestDestroy(rec.Go, "SRMP.ClientWaterDouse");
                    }
                }
                return;
            }

            if (hostActorId > 0 && actors != null)
            {
                GameObject slimeGo = actors.GetHostActorById(hostActorId);
                if (slimeGo != null)
                {
                    GlintController ctrl = slimeGo.GetComponent<GlintController>();
                    if (ctrl != null && GlintCtrlDestroyAllMethod != null)
                    {
                        // Triggers our Host DestroyAllGlints prefix -> broadcasts OpClearSlime to all clients
                        GlintCtrlDestroyAllMethod.Invoke(ctrl, null);
                    }
                }
            }
        }

        // =========================================================================
        // PACKET DISPATCH
        // =========================================================================

        public bool HandlePacket(PacketType type, int senderPeerId, PacketReader pr, ActorSyncModule actors)
        {
            if (type != PacketType.GlintSync) return false;
            if (!IsActorSyncEnabled() || !WorldSyncController.IsInWorld()) return true;

            byte op = pr.ReadByte();
            string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());

            switch (op)
            {
                case OpSpawnOrPhase:
                    if (SessionAuthority.IsClientMode && instId == SessionIdentity.LocalInstanceId)
                    {
                        int glintId = pr.ReadInt32();
                        long hostActorId = pr.ReadInt64();
                        byte phase = pr.ReadByte();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        ApplyRemoteSpawnOrPhase(actors, glintId, hostActorId, phase, pos, rot);
                    }
                    return true;

                case OpExplode:
                    if (SessionAuthority.IsClientMode && instId == SessionIdentity.LocalInstanceId)
                    {
                        int glintId = pr.ReadInt32();
                        long hostActorId = pr.ReadInt64();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        ApplyRemoteExplode(actors, glintId, hostActorId, pos, rot);
                    }
                    return true;

                case OpDestroy:
                    if (SessionAuthority.IsClientMode && instId == SessionIdentity.LocalInstanceId)
                    {
                        int glintId = pr.ReadInt32();
                        byte reason = pr.ReadByte();
                        ApplyRemoteDestroy(glintId, reason);
                    }
                    return true;

                case OpClearSlime:
                    if (SessionAuthority.IsClientMode && instId == SessionIdentity.LocalInstanceId)
                    {
                        long hostActorId = pr.ReadInt64();
                        ClearClientSlimeGlints(hostActorId);
                    }
                    return true;

                case OpSnapshot:
                    if (SessionAuthority.IsClientMode && instId == SessionIdentity.LocalInstanceId)
                    {
                        int count = pr.ReadInt32();
                        for (int i = 0; i < count; i++)
                        {
                            int glintId = pr.ReadInt32();
                            long hostActorId = pr.ReadInt64();
                            byte phase = pr.ReadByte();
                            Vector3 pos = pr.ReadVector3();
                            Quaternion rot = pr.ReadQuaternion();
                            ApplyRemoteSpawnOrPhase(actors, glintId, hostActorId, phase, pos, rot);
                        }
                    }
                    return true;

                case OpRequestSnapshot:
                    if (SessionAuthority.IsLocalAuthority && SessionAuthority.HasAuthorityOver(instId))
                    {
                        SendSnapshotToPeer(senderPeerId);
                    }
                    return true;

                case OpClientWaterDouse:
                    if (SessionAuthority.IsLocalAuthority && SessionAuthority.HasAuthorityOver(instId))
                    {
                        long hostActorId = pr.ReadInt64();
                        int glintId = pr.ReadInt32();
                        HandleClientWaterDouseOnHost(actors, hostActorId, glintId);
                    }
                    return true;

                case OpStateBatch:
                    if (SessionAuthority.IsClientMode && instId == SessionIdentity.LocalInstanceId)
                    {
                        int count = pr.ReadUInt16();
                        for (int i = 0; i < count; i++)
                        {
                            int glintId = pr.ReadInt32();
                            Vector3 pos = pr.ReadVector3();
                            Quaternion rot = pr.ReadCompressedQuaternion();
                            ClientGlintRecord rec;
                            if (_clientGlintsById.TryGetValue(glintId, out rec) && rec != null)
                            {
                                rec.TargetPos = pos;
                                rec.TargetRot = rot;
                                rec.HasTarget = true;
                                if (rec.Go != null && !rec.Go.activeInHierarchy)
                                {
                                    rec.Go.transform.position = pos;
                                    rec.Go.transform.rotation = rot;
                                }
                            }
                        }
                    }
                    return true;
            }

            return true;
        }
    }
}
