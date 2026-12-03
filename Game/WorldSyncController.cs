using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher;
using MonomiPark.SlimeRancher.DataModel;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game
{
    /// <summary>
    /// Host-authoritative world synchronization controller (v0.2).
    /// Handles full WorldSnapshot on join, spatial actor delta sync,
    /// vacpack ownership handoff, ranch plots, time, and shared currency.
    /// </summary>
    public sealed class WorldSyncController : MonoBehaviour
    {
        public static WorldSyncController Instance { get; private set; }

        public const string RemoteGameName = "__SRMP_REMOTE_GAME__";
        public const string RemoteSaveName = "__SRMP_REMOTE__";
        public const string RemoteGameId = "__SRMP_REMOTE_ID__";

        /// <summary>
        /// Reentrancy guard: true while applying remote changes locally.
        /// </summary>
        public static bool IsApplyingRemote { get; private set; }
        public static byte[] PendingRemoteSaveBytes { get; private set; }
        public bool IsClientWorldReady { get; private set; }

        private struct ActorDistPair
        {
            public ActorModel Model;
            public float DistSqr;
        }

        private struct SentState
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public float LastSentTime;
        }

        private sealed class OwnerRecord
        {
            public int PeerId;
            public float LastHeartbeat;
        }

        private float _nextPlayerSendTime;
        private float _nextWorldTimeSync;
        private float _nextActorBatchTime;
        private float _nextAvatarCheckTime;

        private vp_FPCamera _cachedCamera;
        private WeaponVacuum _cachedVac;
        private GameObject _cachedPlayerObj;

        // Client mapping: HostActorId <-> Local GameObject
        private readonly Dictionary<long, GameObject> _remoteActorsByHostId = new Dictionary<long, GameObject>();
        private readonly Dictionary<int, long> _instanceIdToHostId = new Dictionary<int, long>();
        private readonly Dictionary<long, float> _pendingDestroyIds = new Dictionary<long, float>();

        // Client ExpelAmmo capture
        public static bool IsClientExpelling { get; set; }
        public static GameObject LastClientExpelledObj { get; set; }

        public static void DestroyTempClientObject(GameObject obj)
        {
            if (obj == null) return;
            IsApplyingRemote = true;
            try
            {
                Destroyer.DestroyActor(obj, "SRMP.ClientExpelReplace", true);
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        // Host mapping & delta state
        private readonly Dictionary<long, GameObject> _hostActorsById = new Dictionary<long, GameObject>();
        private readonly Dictionary<long, SentState> _lastSentActorStates = new Dictionary<long, SentState>();
        private readonly Dictionary<long, OwnerRecord> _actorOwners = new Dictionary<long, OwnerRecord>();
        private readonly List<long> _cleanupIds = new List<long>();

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        public static bool IsInWorld()
        {
            return !Levels.isSpecial()
                && SceneContext.Instance != null
                && SceneContext.Instance.Player != null
                && SceneContext.Instance.GameModel != null;
        }

        public static bool IsSyncableIdent(Identifiable.Id id)
        {
            return Identifiable.IsSlime(id) || Identifiable.IsPlort(id) || Identifiable.IsFood(id);
        }

        public void ResetSyncState()
        {
            IsClientWorldReady = false;
            PendingRemoteSaveBytes = null;
            IsClientExpelling = false;
            LastClientExpelledObj = null;
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();
            _pendingDestroyIds.Clear();
            _hostActorsById.Clear();
            _lastSentActorStates.Clear();
            _actorOwners.Clear();
        }

        private void Update()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting) return;
            if (!IsInWorld()) return;

            float now = Time.realtimeSinceStartup;

            if (now >= _nextAvatarCheckTime)
            {
                _nextAvatarCheckTime = now + 0.5f;
                net.EnsureAllAvatars();
            }

            float tickInterval = 1f / Mathf.Clamp(Plugin.Instance != null ? Plugin.Instance.TickRateHz.Value : 20, 5, 60);
            if (now >= _nextPlayerSendTime)
            {
                _nextPlayerSendTime = now + tickInterval;
                SendLocalPlayerTransform(net);
            }

            if (net.Role == NetworkRole.Client)
            {
                ExpirePendingDestroys(now);
            }

            if (net.Role == NetworkRole.Host)
            {
                ExpireStaleOwners(now);

                if (Plugin.Instance != null && Plugin.Instance.SyncTime.Value && now >= _nextWorldTimeSync)
                {
                    _nextWorldTimeSync = now + 1.0f;
                    SendWorldTime(net);
                }

                if (Plugin.Instance != null && Plugin.Instance.SyncActors.Value && now >= _nextActorBatchTime)
                {
                    _nextActorBatchTime = now + 0.066f; // ~15 Hz
                    SendNearbyActorBatch(net, now);
                }
            }
        }

        private void CachePlayerComponents()
        {
            GameObject player = SceneContext.Instance.Player;
            if (player != _cachedPlayerObj)
            {
                _cachedPlayerObj = player;
                _cachedCamera = player != null ? player.GetComponentInChildren<vp_FPCamera>() : null;
                _cachedVac = player != null ? player.GetComponentInChildren<WeaponVacuum>() : null;
            }
        }

        private void SendLocalPlayerTransform(NetworkManager net)
        {
            CachePlayerComponents();
            if (_cachedPlayerObj == null) return;

            Vector3 pos = _cachedPlayerObj.transform.position;
            float yaw = _cachedPlayerObj.transform.eulerAngles.y;
            float pitch = _cachedCamera != null ? _cachedCamera.Pitch : 0f;
            bool vacActive = _cachedVac != null && _cachedVac.InVacMode();
            int zoneId = SceneContext.Instance.PlayerZoneTracker != null
                ? (int)SceneContext.Instance.PlayerZoneTracker.GetCurrentZone()
                : 0;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(net.LocalPlayerId);
                pw.WriteVector3(pos);
                pw.WriteSingle(yaw);
                pw.WriteSingle(pitch);
                pw.WriteBool(vacActive);
                pw.WriteInt32(zoneId);
                net.SendReliable(PacketType.PlayerTransform, pw.ToArray(), -1);
            }
        }

        private static void SendWorldTime(NetworkManager net)
        {
            if (SceneContext.Instance.TimeDirector == null) return;
            double wt = SceneContext.Instance.TimeDirector.WorldTime();
            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteDouble(wt);
                net.SendReliable(PacketType.WorldTimeSync, pw.ToArray(), -1);
            }
        }

        // --- Host Snapshot & Spatial Delta Sync ---

        public void SendWorldSaveToPeer(int peerId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Host || !IsInWorld()) return;
            if (GameContext.Instance == null || GameContext.Instance.AutoSaveDirector == null) return;

            SavedGame sg = GameContext.Instance.AutoSaveDirector.SavedGame;
            if (sg == null)
            {
                SendWorldSnapshotToPeer(peerId);
                return;
            }

            try
            {
                RebuildHostActorCacheIfEmpty();
                sg.Pull(SceneContext.Instance.GameModel);
                byte[] rawBytes;
                using (MemoryStream ms = new MemoryStream())
                {
                    sg.Save(ms);
                    rawBytes = ms.ToArray();
                }

                byte[] compressed = CompressBytes(rawBytes);
                using (PacketWriter pw = new PacketWriter())
                {
                    pw.WriteBytes(compressed);
                    net.SendToPeer(peerId, PacketType.WorldSaveData, pw.ToArray());
                }
                Plugin.Log.LogInfo(string.Format("[SRMP] Partida del Host enviada a peer #{0} ({1} KB comprimido / {2} KB raw).",
                    peerId, compressed.Length / 1024, rawBytes.Length / 1024));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error serializando SavedGame, usando fallback WorldSnapshot: " + ex.Message);
                SendWorldSnapshotToPeer(peerId);
            }
        }

        public void OnLocalGameLoaded()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting) return;

            if (net.Role == NetworkRole.Client)
            {
                IsClientWorldReady = true;
                IndexLoadedClientActors();
                net.EnsureAllAvatars();
                net.AddSystemChat("Mundo del Host cargado correctamente.");
                Plugin.Log.LogInfo("[SRMP] Cliente cargo partida del Host. Actores indexados: " + _remoteActorsByHostId.Count);
            }
            else if (net.Role == NetworkRole.Host)
            {
                foreach (RemotePlayerInfo rp in net.RemotePlayers)
                {
                    SendWorldSaveToPeer(rp.PlayerId);
                }
            }
        }

        private void IndexLoadedClientActors()
        {
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();

            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                Identifiable idComp = all[i];
                if (idComp == null || idComp.gameObject == null) continue;
                if (!IsSyncableIdent(idComp.id)) continue;

                long actorId = Identifiable.GetActorId(idComp.gameObject);
                if (actorId > 0)
                {
                    AttachPuppetComponent(actorId, idComp.gameObject, idComp.transform.position, idComp.transform.rotation);
                }
            }
        }

        private void AttachPuppetComponent(long hostActorId, GameObject go, Vector3 pos, Quaternion rot)
        {
            PuppetActor puppet = go.GetComponent<PuppetActor>();
            if (puppet == null) puppet = go.AddComponent<PuppetActor>();
            puppet.HostActorId = hostActorId;
            puppet.SetTarget(pos, rot);

            _remoteActorsByHostId[hostActorId] = go;
            _instanceIdToHostId[go.GetInstanceID()] = hostActorId;
        }

        public void RegisterOrDeduplicateClientActor(long actorId, Identifiable.Id ident, GameObject go)
        {
            if (go == null || actorId <= 0 || !IsSyncableIdent(ident)) return;

            GameObject existing;
            if (IsPendingDestroyOnClient(actorId) || (_remoteActorsByHostId.TryGetValue(actorId, out existing) && existing != null && existing != go))
            {
                DestroyTempClientObject(go);
                return;
            }

            AttachPuppetComponent(actorId, go, go.transform.position, go.transform.rotation);
        }

        private static byte[] CompressBytes(byte[] raw)
        {
            using (MemoryStream outMs = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(outMs, CompressionMode.Compress, true))
                {
                    gz.Write(raw, 0, raw.Length);
                }
                return outMs.ToArray();
            }
        }

        private static byte[] DecompressBytes(byte[] compressed)
        {
            using (MemoryStream inMs = new MemoryStream(compressed))
            using (GZipStream gz = new GZipStream(inMs, CompressionMode.Decompress))
            using (MemoryStream outMs = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = gz.Read(buf, 0, buf.Length)) > 0)
                {
                    outMs.Write(buf, 0, read);
                }
                return outMs.ToArray();
            }
        }

        public void SendWorldSnapshotToPeer(int peerId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Host || !IsInWorld()) return;

            RebuildHostActorCacheIfEmpty();

            using (PacketWriter pw = new PacketWriter())
            {
                double wt = SceneContext.Instance.TimeDirector != null ? SceneContext.Instance.TimeDirector.WorldTime() : 0.0;
                int currency = SceneContext.Instance.PlayerState != null ? SceneContext.Instance.PlayerState.GetCurrency() : 0;
                pw.WriteDouble(wt);
                pw.WriteInt32(currency);

                // 1. Ranch plots + upgrades
                Dictionary<string, LandPlotModel> plots = SceneContext.Instance.GameModel.AllLandPlots();
                List<KeyValuePair<string, LandPlotModel>> nonEmptyPlots = new List<KeyValuePair<string, LandPlotModel>>();
                if (plots != null)
                {
                    foreach (KeyValuePair<string, LandPlotModel> kv in plots)
                    {
                        if (kv.Value != null && kv.Value.typeId != LandPlot.Id.NONE && kv.Value.typeId != LandPlot.Id.EMPTY)
                        {
                            nonEmptyPlots.Add(kv);
                        }
                    }
                }

                pw.WriteInt32(nonEmptyPlots.Count);
                for (int i = 0; i < nonEmptyPlots.Count; i++)
                {
                    string plotId = nonEmptyPlots[i].Key;
                    LandPlotModel pm = nonEmptyPlots[i].Value;
                    pw.WriteString(plotId);
                    pw.WriteInt32((int)pm.typeId);
                    int upCount = pm.upgrades != null ? pm.upgrades.Count : 0;
                    pw.WriteInt32(upCount);
                    if (pm.upgrades != null)
                    {
                        foreach (LandPlot.Upgrade up in pm.upgrades)
                        {
                            pw.WriteInt32((int)up);
                        }
                    }
                }

                // 2. Nearest syncable actors
                List<ActorDistPair> actors = CollectSortedNearbyActors(net, 100f * 100f, 150);
                pw.WriteInt32(actors.Count);
                for (int i = 0; i < actors.Count; i++)
                {
                    ActorModel am = actors[i].Model;
                    pw.WriteInt64(am.actorId);
                    pw.WriteInt32((int)am.ident);
                    pw.WriteInt32((int)am.currRegionSetId);
                    pw.WriteVector3(am.GetPos());
                    pw.WriteQuaternion(am.GetRot());
                }

                net.SendToPeer(peerId, PacketType.WorldSnapshot, pw.ToArray());
            }
        }

        private List<ActorDistPair> CollectSortedNearbyActors(NetworkManager net, float maxDistSqr, int maxCount)
        {
            List<ActorDistPair> candidates = new List<ActorDistPair>(128);
            Dictionary<long, ActorModel> allActors = SceneContext.Instance.GameModel.AllActors();
            if (allActors == null || allActors.Count == 0) return candidates;

            Vector3 hostPos = SceneContext.Instance.Player.transform.position;
            foreach (ActorModel am in allActors.Values)
            {
                if (am == null || !IsSyncableIdent(am.ident)) continue;

                Vector3 actorPos = am.GetPos();
                float minD2 = (actorPos - hostPos).sqrMagnitude;
                foreach (RemotePlayerInfo rp in net.RemotePlayers)
                {
                    float d2 = (actorPos - rp.Position).sqrMagnitude;
                    if (d2 < minD2) minD2 = d2;
                }

                if (minD2 <= maxDistSqr)
                {
                    candidates.Add(new ActorDistPair { Model = am, DistSqr = minD2 });
                }
            }

            candidates.Sort(delegate (ActorDistPair a, ActorDistPair b)
            {
                return a.DistSqr.CompareTo(b.DistSqr);
            });

            if (candidates.Count > maxCount)
            {
                candidates.RemoveRange(maxCount, candidates.Count - maxCount);
            }
            return candidates;
        }

        private void SendNearbyActorBatch(NetworkManager net, float now)
        {
            List<ActorDistPair> nearby = CollectSortedNearbyActors(net, 80f * 80f, 120);
            if (nearby.Count == 0) return;

            List<ActorModel> toSend = new List<ActorModel>(nearby.Count);
            for (int i = 0; i < nearby.Count; i++)
            {
                ActorModel am = nearby[i].Model;
                if (_actorOwners.ContainsKey(am.actorId)) continue; // Remote client currently owns this actor

                Vector3 pos = am.GetPos();
                Quaternion rot = am.GetRot();
                SentState prev;
                bool hasPrev = _lastSentActorStates.TryGetValue(am.actorId, out prev);

                bool moved = !hasPrev
                    || (pos - prev.Pos).sqrMagnitude > 0.002f
                    || Quaternion.Angle(rot, prev.Rot) > 1.5f
                    || (now - prev.LastSentTime) >= 0.9f;

                if (moved)
                {
                    toSend.Add(am);
                    _lastSentActorStates[am.actorId] = new SentState
                    {
                        Pos = pos,
                        Rot = rot,
                        LastSentTime = now
                    };
                }
            }

            if (toSend.Count == 0) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(toSend.Count);
                for (int i = 0; i < toSend.Count; i++)
                {
                    ActorModel am = toSend[i];
                    pw.WriteInt64(am.actorId);
                    pw.WriteInt32((int)am.ident);
                    pw.WriteInt32((int)am.currRegionSetId);
                    pw.WriteVector3(am.GetPos());
                    pw.WriteQuaternion(am.GetRot());
                }
                net.SendReliable(PacketType.ActorStateBatch, pw.ToArray(), -1);
            }
        }

        // --- Ownership & Lookup Helpers ---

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

        private void RebuildHostActorCacheIfEmpty()
        {
            if (_hostActorsById.Count > 0) return;
            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == null || all[i].gameObject == null) continue;
                long id = Identifiable.GetActorId(all[i].gameObject);
                if (id > 0) _hostActorsById[id] = all[i].gameObject;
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
                long id = Identifiable.GetActorId(all[i].gameObject);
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

        // --- Client -> Host Requests ---

        public void ClaimActorOwnership(long hostActorId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Client || hostActorId <= 0) return;
            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt64(hostActorId);
                net.SendReliable(PacketType.ActorClaimOwnership, pw.ToArray(), -1);
            }
        }

        public void SendOwnedActorUpdate(long hostActorId, Vector3 pos, Quaternion rot)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Client || hostActorId <= 0) return;
            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt64(hostActorId);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                net.SendReliable(PacketType.ActorClientUpdate, pw.ToArray(), -1);
            }
        }

        public void ReleaseActorOwnership(long hostActorId, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Client || hostActorId <= 0) return;
            using (PacketWriter pw = new PacketWriter())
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
            if (net == null || net.Role != NetworkRole.Client || IsApplyingRemote) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;
            if (!IsSyncableIdent(ident)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32((int)ident);
                pw.WriteInt32((int)reg);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                pw.WriteVector3(vel);
                net.SendReliable(PacketType.ClientSpawnActorRequest, pw.ToArray(), -1);
            }
        }

        // --- Local Event Notifications ---

        public void ApplyInitialWorldState(double worldTime, int currency)
        {
            if (!IsInWorld()) return;
            if (Plugin.Instance != null && Plugin.Instance.SyncTime.Value)
            {
                ApplyRemoteWorldTime(worldTime, true);
            }
            if (Plugin.Instance != null && Plugin.Instance.SharedMoney.Value)
            {
                ApplyRemoteCurrency(currency);
            }
        }

        public void NotifyLocalCurrencyChanged(int newTotal)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (Plugin.Instance == null || !Plugin.Instance.SharedMoney.Value) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(newTotal);
                net.SendReliable(PacketType.CurrencySync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalActorSpawned(long actorId, Identifiable.Id ident, RegionRegistry.RegionSetId regionSetId, Vector3 pos, Quaternion rot, GameObject go)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Host || IsApplyingRemote) return;

            RegisterHostActor(actorId, go);

            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;
            if (!IsSyncableIdent(ident)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt64(actorId);
                pw.WriteInt32((int)ident);
                pw.WriteInt32((int)regionSetId);
                pw.WriteVector3(pos);
                pw.WriteQuaternion(rot);
                net.SendReliable(PacketType.ActorSpawned, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalActorDestroyed(GameObject actorObj)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || IsApplyingRemote || actorObj == null) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return;

            if (net.Role == NetworkRole.Host)
            {
                long actorId = Identifiable.GetActorId(actorObj);
                if (actorId <= 0) return;
                _hostActorsById.Remove(actorId);
                _lastSentActorStates.Remove(actorId);
                _actorOwners.Remove(actorId);

                using (PacketWriter pw = new PacketWriter())
                {
                    pw.WriteInt64(actorId);
                    net.SendReliable(PacketType.ActorDestroyed, pw.ToArray(), -1);
                }
            }
            else if (net.Role == NetworkRole.Client)
            {
                long hostActorId;
                if (_instanceIdToHostId.TryGetValue(actorObj.GetInstanceID(), out hostActorId))
                {
                    _instanceIdToHostId.Remove(actorObj.GetInstanceID());
                    _remoteActorsByHostId.Remove(hostActorId);
                    _pendingDestroyIds[hostActorId] = Time.realtimeSinceStartup + 2.5f;
                    using (PacketWriter pw = new PacketWriter())
                    {
                        pw.WriteInt64(hostActorId);
                        net.SendReliable(PacketType.ClientDestroyActorRequest, pw.ToArray(), -1);
                    }
                }
            }
        }

        private static readonly MethodInfo GordoSetEatenCountMethod = AccessTools.Method(typeof(GordoEat), "SetEatenCount", new Type[] { typeof(int) });

        public void NotifyLocalKeysChanged()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (!IsInWorld()) return;

            PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
            if (pm == null) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(pm.keys);
                net.SendReliable(PacketType.KeysSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalDoorStateChanged(string doorId, AccessDoor.State state)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(doorId)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(doorId);
                pw.WriteInt32((int)state);
                net.SendReliable(PacketType.DoorStateSync, pw.ToArray(), -1);
            }
        }

        public void NotifyHostGordoEatenCount(string gordoId, int eatenCount)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Host || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(gordoId)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(gordoId);
                pw.WriteInt32(eatenCount);
                net.SendReliable(PacketType.GordoSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalTreasurePodOpened(string podId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(podId)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(podId);
                net.SendReliable(PacketType.TreasurePodOpened, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPuzzleSlotFilled(string slotId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(slotId)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(slotId);
                net.SendReliable(PacketType.PuzzleSlotFilled, pw.ToArray(), -1);
            }
        }

        // --- Block B: Market, Silos, Gadgets ---

        private static readonly FieldInfo SiloModelField = AccessTools.Field(typeof(SiloStorage), "model");
        private static readonly FieldInfo SiloAmmoField = AccessTools.Field(typeof(SiloStorage), "ammo");
        private static readonly FieldInfo LandPlotGameObjField = AccessTools.Field(typeof(LandPlotModel), "gameObj");
        private static readonly FieldInfo GadgetSiteModelField = AccessTools.Field(typeof(GadgetSite), "model");
        private static readonly FieldInfo GadgetSiteAttachedField = AccessTools.Field(typeof(GadgetSite), "attached");

        public void NotifyLocalPlortSold(Identifiable.Id id, int count)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (id == Identifiable.Id.NONE || count <= 0) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32((int)id);
                pw.WriteInt32(count);
                net.SendReliable(PacketType.PlortSold, pw.ToArray(), -1);
            }
        }

        public void NotifyHostMarketReset(WorldModel wm, int day)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || net.Role != NetworkRole.Host || IsApplyingRemote || wm == null || wm.marketSaturation == null) return;

            using (PacketWriter pw = new PacketWriter())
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

        public static string GetPlotIdForSilo(SiloStorage silo)
        {
            if (silo == null) return null;
            LandPlotLocation loc = silo.GetComponentInParent<LandPlotLocation>();
            if (loc != null && !string.IsNullOrEmpty(loc.id)) return loc.id;

            if (SiloModelField != null && LandPlotGameObjField != null)
            {
                LandPlotModel lpm = SiloModelField.GetValue(silo) as LandPlotModel;
                if (lpm != null)
                {
                    GameObject go = LandPlotGameObjField.GetValue(lpm) as GameObject;
                    if (go != null)
                    {
                        LandPlotLocation loc2 = go.GetComponentInParent<LandPlotLocation>();
                        if (loc2 != null) return loc2.id;
                    }
                }
            }
            return null;
        }

        public void NotifyLocalSiloChanged(SiloStorage silo)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote || silo == null) return;
            if (Plugin.Instance != null && !Plugin.Instance.SyncPlots.Value) return;

            string plotId = GetPlotIdForSilo(silo);
            if (string.IsNullOrEmpty(plotId)) return;

            Ammo ammo = silo.GetRelevantAmmo();
            if (ammo == null) return;

            int numSlots = Math.Max(0, silo.numSlots);
            using (PacketWriter pw = new PacketWriter())
            {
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

        public static string GetGadgetSiteId(GadgetSite site)
        {
            if (site == null) return null;
            if (GadgetSiteModelField != null)
            {
                GadgetSiteModel gsm = GadgetSiteModelField.GetValue(site) as GadgetSiteModel;
                if (gsm != null && !string.IsNullOrEmpty(gsm.id)) return gsm.id;
            }
            IdHandler idh = site.GetComponent<IdHandler>();
            return idh != null ? idh.id : null;
        }

        public void NotifyLocalGadgetPlaced(GadgetSite site, GadgetModel gadgetModel)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote || site == null || gadgetModel == null) return;

            string siteId = GetGadgetSiteId(site);
            if (string.IsNullOrEmpty(siteId)) return;

            Quaternion rot = Quaternion.identity;
            GameObject attached = site.GetAttached();
            if (attached != null) rot = attached.transform.rotation;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(siteId);
                pw.WriteInt32((int)gadgetModel.ident);
                pw.WriteQuaternion(rot);
                net.SendReliable(PacketType.GadgetPlaced, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalGadgetRemoved(GadgetSite site)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote || site == null) return;

            string siteId = GetGadgetSiteId(site);
            if (string.IsNullOrEmpty(siteId)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(siteId);
                net.SendReliable(PacketType.GadgetRemoved, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalGadgetRotated(GadgetSite site)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote || site == null) return;

            string siteId = GetGadgetSiteId(site);
            GameObject attached = site.GetAttached();
            if (string.IsNullOrEmpty(siteId) || attached == null) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(siteId);
                pw.WriteQuaternion(attached.transform.rotation);
                net.SendReliable(PacketType.GadgetRotated, pw.ToArray(), -1);
            }
        }

        // --- Block C: Refinery/Blueprints, Switches, Oasis, Feeder Speed, Sleep ---

        public void NotifyLocalGadgetsInventoryChanged()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (!IsInWorld()) return;

            GadgetsModel gm = SceneContext.Instance.GameModel.GetGadgetsModel();
            if (gm == null) return;

            using (PacketWriter pw = new PacketWriter())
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
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(switchId)) return;

            using (PacketWriter pw = new PacketWriter())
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
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(oasisId)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(oasisId);
                net.SendReliable(PacketType.OasisLiveSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalFeederSpeed(SlimeFeeder feeder, SlimeFeeder.FeedSpeed speed)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote || feeder == null) return;
            if (Plugin.Instance != null && !Plugin.Instance.SyncPlots.Value) return;

            LandPlotLocation loc = feeder.GetComponentInParent<LandPlotLocation>();
            if (loc == null || string.IsNullOrEmpty(loc.id)) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(loc.id);
                pw.WriteInt32((int)speed);
                net.SendReliable(PacketType.FeederSpeedSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalFastForward(double fastForwardUntil)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (Plugin.Instance != null && !Plugin.Instance.SyncTime.Value) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteDouble(fastForwardUntil);
                net.SendReliable(PacketType.TimeFastForward, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPlotReplaced(string plotId, LandPlot.Id typeId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(plotId)) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncPlots.Value) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(plotId);
                pw.WriteInt32((int)typeId);
                net.SendReliable(PacketType.PlotReplaced, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPlotUpgraded(string plotId, LandPlot.Upgrade upgrade)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !net.IsConnectedOrHosting || IsApplyingRemote) return;
            if (string.IsNullOrEmpty(plotId)) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncPlots.Value) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteString(plotId);
                pw.WriteInt32((int)upgrade);
                net.SendReliable(PacketType.PlotUpgraded, pw.ToArray(), -1);
            }
        }

        // --- Packet Handling ---

        public void HandleWorldPacket(PacketType type, int senderPeerId, PacketReader pr, byte[] rawPayload)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            switch (type)
            {
                case PacketType.WorldSaveData:
                    if (net.Role == NetworkRole.Client)
                    {
                        ApplyWorldSaveData(pr);
                    }
                    break;

                case PacketType.WorldSnapshot:
                    if (net.Role == NetworkRole.Client)
                    {
                        ApplyWorldSnapshot(pr);
                    }
                    break;

                case PacketType.WorldTimeSync:
                    if (net.Role == NetworkRole.Client && Plugin.Instance != null && Plugin.Instance.SyncTime.Value)
                    {
                        ApplyRemoteWorldTime(pr.ReadDouble(), false);
                    }
                    break;

                case PacketType.CurrencySync:
                    if (Plugin.Instance != null && Plugin.Instance.SharedMoney.Value)
                    {
                        ApplyRemoteCurrency(pr.ReadInt32());
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.CurrencySync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.ActorSpawned:
                    if (net.Role == NetworkRole.Client && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        long hostActorId = pr.ReadInt64();
                        Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                        RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                    }
                    break;

                case PacketType.ActorStateBatch:
                    if (net.Role == NetworkRole.Client && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        ApplyRemoteActorBatch(pr);
                    }
                    break;

                case PacketType.ActorDestroyed:
                    if (net.Role == NetworkRole.Client && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        DestroyRemoteActor(pr.ReadInt64());
                    }
                    break;

                case PacketType.PlotReplaced:
                    if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
                    {
                        string plotId = pr.ReadString();
                        LandPlot.Id plotType = (LandPlot.Id)pr.ReadInt32();
                        ApplyRemotePlotReplaced(plotId, plotType);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.PlotReplaced, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.PlotUpgraded:
                    if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
                    {
                        string plotId = pr.ReadString();
                        LandPlot.Upgrade upgrade = (LandPlot.Upgrade)pr.ReadInt32();
                        ApplyRemotePlotUpgraded(plotId, upgrade);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.PlotUpgraded, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.ClientSpawnActorRequest:
                    if (net.Role == NetworkRole.Host && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                        RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        Vector3 vel = pr.ReadVector3();
                        SpawnActorFromClientRequest(ident, reg, pos, rot, vel);
                    }
                    break;

                case PacketType.ClientDestroyActorRequest:
                    if (net.Role == NetworkRole.Host && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        DestroyAuthoritativeActorOnHost(pr.ReadInt64());
                    }
                    break;

                case PacketType.ActorClaimOwnership:
                    if (net.Role == NetworkRole.Host)
                    {
                        long actorId = pr.ReadInt64();
                        _actorOwners[actorId] = new OwnerRecord { PeerId = senderPeerId, LastHeartbeat = Time.realtimeSinceStartup };
                    }
                    break;

                case PacketType.ActorClientUpdate:
                    if (net.Role == NetworkRole.Host)
                    {
                        long actorId = pr.ReadInt64();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        ApplyOwnedActorUpdateOnHost(senderPeerId, actorId, pos, rot);
                    }
                    break;

                case PacketType.ActorReleaseOwnership:
                    if (net.Role == NetworkRole.Host)
                    {
                        long actorId = pr.ReadInt64();
                        Vector3 pos = pr.ReadVector3();
                        Quaternion rot = pr.ReadQuaternion();
                        Vector3 vel = pr.ReadVector3();
                        ReleaseOwnedActorOnHost(senderPeerId, actorId, pos, rot, vel);
                    }
                    break;

                case PacketType.KeysSync:
                    ApplyRemoteKeys(pr.ReadInt32());
                    if (net.Role == NetworkRole.Host)
                    {
                        net.SendReliable(PacketType.KeysSync, rawPayload, senderPeerId);
                    }
                    break;

                case PacketType.DoorStateSync:
                    {
                        string doorId = pr.ReadString();
                        AccessDoor.State doorState = (AccessDoor.State)pr.ReadInt32();
                        ApplyRemoteDoorState(doorId, doorState);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.DoorStateSync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.GordoSync:
                    if (net.Role == NetworkRole.Client)
                    {
                        string gordoId = pr.ReadString();
                        int eatenCount = pr.ReadInt32();
                        ApplyRemoteGordoEatenCount(gordoId, eatenCount);
                    }
                    break;

                case PacketType.TreasurePodOpened:
                    {
                        string podId = pr.ReadString();
                        ApplyRemoteTreasurePodOpened(podId);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.TreasurePodOpened, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.PuzzleSlotFilled:
                    {
                        string slotId = pr.ReadString();
                        ApplyRemotePuzzleSlotFilled(slotId);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.PuzzleSlotFilled, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.PlortSold:
                    {
                        Identifiable.Id id = (Identifiable.Id)pr.ReadInt32();
                        int count = pr.ReadInt32();
                        ApplyRemotePlortSold(id, count);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.PlortSold, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.MarketSync:
                    if (net.Role == NetworkRole.Client)
                    {
                        int day = pr.ReadInt32();
                        int n = pr.ReadInt32();
                        Dictionary<Identifiable.Id, float> sat = new Dictionary<Identifiable.Id, float>(n);
                        for (int i = 0; i < n; i++)
                        {
                            Identifiable.Id k = (Identifiable.Id)pr.ReadInt32();
                            float v = pr.ReadSingle();
                            sat[k] = v;
                        }
                        ApplyRemoteMarketSync(day, sat);
                    }
                    break;

                case PacketType.SiloSync:
                    if (Plugin.Instance == null || Plugin.Instance.SyncPlots.Value)
                    {
                        string plotId = pr.ReadString();
                        SiloStorage.StorageType st = (SiloStorage.StorageType)pr.ReadInt32();
                        int numSlots = pr.ReadInt32();
                        int[] ids = new int[numSlots];
                        int[] counts = new int[numSlots];
                        for (int i = 0; i < numSlots; i++)
                        {
                            ids[i] = pr.ReadInt32();
                            counts[i] = pr.ReadInt32();
                        }
                        ApplyRemoteSiloSync(plotId, st, ids, counts);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.SiloSync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.GadgetPlaced:
                    {
                        string siteId = pr.ReadString();
                        Gadget.Id gadgetId = (Gadget.Id)pr.ReadInt32();
                        Quaternion rot = pr.ReadQuaternion();
                        ApplyRemoteGadgetPlaced(siteId, gadgetId, rot);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.GadgetPlaced, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.GadgetRemoved:
                    {
                        string siteId = pr.ReadString();
                        ApplyRemoteGadgetRemoved(siteId);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.GadgetRemoved, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.GadgetRotated:
                    {
                        string siteId = pr.ReadString();
                        Quaternion rot = pr.ReadQuaternion();
                        ApplyRemoteGadgetRotated(siteId, rot);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.GadgetRotated, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.GadgetsInventorySync:
                    {
                        ApplyRemoteGadgetsInventory(pr);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.GadgetsInventorySync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.SwitchStateSync:
                    {
                        string switchId = pr.ReadString();
                        SwitchHandler.State state = (SwitchHandler.State)pr.ReadInt32();
                        bool immediate = pr.ReadBool();
                        ApplyRemoteSwitchState(switchId, state, immediate);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.SwitchStateSync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.OasisLiveSync:
                    {
                        string oasisId = pr.ReadString();
                        ApplyRemoteOasisLive(oasisId);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.OasisLiveSync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.FeederSpeedSync:
                    if (Plugin.Instance == null || Plugin.Instance.SyncPlots.Value)
                    {
                        string plotId = pr.ReadString();
                        SlimeFeeder.FeedSpeed speed = (SlimeFeeder.FeedSpeed)pr.ReadInt32();
                        ApplyRemoteFeederSpeed(plotId, speed);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.FeederSpeedSync, rawPayload, senderPeerId);
                        }
                    }
                    break;

                case PacketType.TimeFastForward:
                    if (Plugin.Instance == null || Plugin.Instance.SyncTime.Value)
                    {
                        double until = pr.ReadDouble();
                        ApplyRemoteFastForward(until);
                        if (net.Role == NetworkRole.Host)
                        {
                            net.SendReliable(PacketType.TimeFastForward, rawPayload, senderPeerId);
                        }
                    }
                    break;
            }
        }

        private void ApplyWorldSaveData(PacketReader pr)
        {
            if (GameContext.Instance == null || GameContext.Instance.AutoSaveDirector == null) return;
            byte[] compressed = pr.ReadBytes();
            if (compressed == null || compressed.Length == 0) return;

            try
            {
                PendingRemoteSaveBytes = DecompressBytes(compressed);
                IsClientWorldReady = false;
                _remoteActorsByHostId.Clear();
                _instanceIdToHostId.Clear();

                NetworkManager net = NetworkManager.Instance;
                if (net != null)
                {
                    net.AddSystemChat("Cargando partida del Host (" + (PendingRemoteSaveBytes.Length / 1024) + " KB)...");
                }

                GameContext.Instance.AutoSaveDirector.BeginLoad(RemoteGameName, RemoteSaveName, delegate ()
                {
                    Plugin.Log.LogError("[SRMP] Error cargando partida remota del Host.");
                    if (NetworkManager.Instance != null)
                    {
                        NetworkManager.Instance.AddSystemChat("Error al cargar el mundo del Host.");
                    }
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SRMP] Fallo al descomprimir/cargar WorldSaveData: " + ex.Message);
            }
        }

        private void ApplyWorldSnapshot(PacketReader pr)
        {
            if (!IsInWorld()) return;

            double wt = pr.ReadDouble();
            int currency = pr.ReadInt32();
            ApplyInitialWorldState(wt, currency);

            int plotCount = pr.ReadInt32();
            if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
            {
                for (int i = 0; i < plotCount; i++)
                {
                    string plotId = pr.ReadString();
                    LandPlot.Id plotType = (LandPlot.Id)pr.ReadInt32();
                    ApplyRemotePlotReplaced(plotId, plotType);

                    int upCount = pr.ReadInt32();
                    for (int u = 0; u < upCount; u++)
                    {
                        LandPlot.Upgrade up = (LandPlot.Upgrade)pr.ReadInt32();
                        ApplyRemotePlotUpgraded(plotId, up);
                    }
                }
            }
            else
            {
                for (int i = 0; i < plotCount; i++)
                {
                    pr.ReadString();
                    pr.ReadInt32();
                    int upCount = pr.ReadInt32();
                    for (int u = 0; u < upCount; u++) pr.ReadInt32();
                }
            }

            int actorCount = pr.ReadInt32();
            if (Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
            {
                ClearLocalSyncableActors();
                for (int i = 0; i < actorCount; i++)
                {
                    long hostActorId = pr.ReadInt64();
                    Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                    RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                    Vector3 pos = pr.ReadVector3();
                    Quaternion rot = pr.ReadQuaternion();
                    EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                }
                Plugin.Log.LogInfo("[SRMP v0.2] WorldSnapshot aplicado: " + plotCount + " parcelas, " + actorCount + " actores.");
            }
        }

        private void ClearLocalSyncableActors()
        {
            if (!IsInWorld()) return;
            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();

            Identifiable[] allIdents = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            IsApplyingRemote = true;
            try
            {
                for (int i = 0; i < allIdents.Length; i++)
                {
                    Identifiable idComp = allIdents[i];
                    if (idComp == null || idComp.gameObject == null) continue;
                    if (!IsSyncableIdent(idComp.id)) continue;
                    Destroyer.DestroyActor(idComp.gameObject, "SRMP.ClientSnapshotClear", true);
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private void ApplyRemoteActorBatch(PacketReader pr)
        {
            if (!IsInWorld()) return;
            int count = pr.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                long hostActorId = pr.ReadInt64();
                Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                Vector3 pos = pr.ReadVector3();
                Quaternion rot = pr.ReadQuaternion();

                GameObject go = EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                if (go != null)
                {
                    PuppetActor puppet = go.GetComponent<PuppetActor>();
                    if (puppet != null && !puppet.IsLocallyOwned)
                    {
                        puppet.SetTarget(pos, rot);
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

        private GameObject EnsurePuppetActor(long hostActorId, Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot)
        {
            if (!IsInWorld() || GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return null;
            if (IsPendingDestroyOnClient(hostActorId)) return null;

            GameObject existing;
            if (_remoteActorsByHostId.TryGetValue(hostActorId, out existing) && existing != null)
            {
                return existing;
            }

            GameObject prefab = GameContext.Instance.LookupDirector.GetPrefab(ident);
            if (prefab == null) return null;

            reg = SanitizeRegionSet(reg);
            IsApplyingRemote = true;
            try
            {
                GameObject spawned = SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, rot, false);
                if (spawned != null)
                {
                    PuppetActor puppet = spawned.GetComponent<PuppetActor>();
                    if (puppet == null) puppet = spawned.AddComponent<PuppetActor>();
                    puppet.HostActorId = hostActorId;
                    puppet.SetTarget(pos, rot);

                    _remoteActorsByHostId[hostActorId] = spawned;
                    _instanceIdToHostId[spawned.GetInstanceID()] = hostActorId;
                }
                return spawned;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error instanciando puppet " + ident + ": " + ex.Message);
                return null;
            }
            finally
            {
                IsApplyingRemote = false;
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
                    IsApplyingRemote = true;
                    try
                    {
                        Destroyer.DestroyActor(go, "SRMP.RemoteDestroy", true);
                    }
                    finally
                    {
                        IsApplyingRemote = false;
                    }
                }
            }
        }

        private static void SpawnActorFromClientRequest(Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            if (!IsInWorld() || GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;
            GameObject prefab = GameContext.Instance.LookupDirector.GetPrefab(ident);
            if (prefab == null) return;

            reg = SanitizeRegionSet(reg);
            GameObject spawned = SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, rot, false);
            if (spawned != null)
            {
                Rigidbody rb = spawned.GetComponent<Rigidbody>();
                if (rb != null) rb.velocity = vel;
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

        private static void ApplyRemoteWorldTime(double worldTime, bool force)
        {
            if (!IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            if (force || Math.Abs(wm.worldTime - worldTime) > 60.0)
            {
                wm.worldTime = worldTime;
            }
        }

        private static void ApplyRemoteCurrency(int total)
        {
            if (!IsInWorld()) return;
            PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
            if (pm == null) return;

            IsApplyingRemote = true;
            try
            {
                pm.SetCurrency(Math.Max(0, total));
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static LandPlotLocation FindPlotLocation(string plotId)
        {
            if (string.IsNullOrEmpty(plotId)) return null;
            LandPlotLocation[] locations = UnityEngine.Object.FindObjectsOfType<LandPlotLocation>();
            for (int i = 0; i < locations.Length; i++)
            {
                if (locations[i] != null && locations[i].id == plotId) return locations[i];
            }
            return null;
        }

        private static void ApplyRemotePlotReplaced(string plotId, LandPlot.Id plotType)
        {
            if (!IsInWorld() || GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;
            LandPlotLocation loc = FindPlotLocation(plotId);
            if (loc == null) return;

            LandPlot oldPlot = loc.GetComponentInChildren<LandPlot>();
            if (oldPlot != null && oldPlot.typeId == plotType) return;

            GameObject prefab = GameContext.Instance.LookupDirector.GetPlotPrefab(plotType);
            if (oldPlot == null || prefab == null) return;

            IsApplyingRemote = true;
            try
            {
                loc.Replace(oldPlot, prefab);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error replicando plot " + plotId + ": " + ex.Message);
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemotePlotUpgraded(string plotId, LandPlot.Upgrade upgrade)
        {
            if (!IsInWorld()) return;
            LandPlotLocation loc = FindPlotLocation(plotId);
            if (loc == null) return;

            LandPlot plot = loc.GetComponentInChildren<LandPlot>();
            if (plot == null || plot.HasUpgrade(upgrade)) return;

            IsApplyingRemote = true;
            try
            {
                plot.AddUpgrade(upgrade);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error replicando mejora en plot " + plotId + ": " + ex.Message);
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteKeys(int keys)
        {
            if (!IsInWorld()) return;
            PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
            if (pm == null) return;

            IsApplyingRemote = true;
            try
            {
                pm.SetKeys(Math.Max(0, keys));
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteDoorState(string doorId, AccessDoor.State state)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(doorId)) return;
            AccessDoor[] doors = UnityEngine.Object.FindObjectsOfType<AccessDoor>();
            IsApplyingRemote = true;
            try
            {
                for (int i = 0; i < doors.Length; i++)
                {
                    AccessDoor d = doors[i];
                    if (d != null && d.id == doorId)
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
                        break;
                    }
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteGordoEatenCount(string gordoId, int eatenCount)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(gordoId)) return;

            GordoModel gm = SceneContext.Instance.GameModel.GetGordoModel(gordoId);
            if (gm != null)
            {
                gm.gordoEatenCount = eatenCount;
            }

            GordoEat[] gordos = UnityEngine.Object.FindObjectsOfType<GordoEat>();
            IsApplyingRemote = true;
            try
            {
                for (int i = 0; i < gordos.Length; i++)
                {
                    GordoEat g = gordos[i];
                    if (g == null || g.id != gordoId) continue;

                    if (GordoSetEatenCountMethod != null)
                    {
                        GordoSetEatenCountMethod.Invoke(g, new object[] { eatenCount });
                    }

                    if (eatenCount != GordoEat.ALREADY_BURST_FLAG && eatenCount >= g.GetTargetCount() && !g.HasPopped())
                    {
                        g.StartCoroutine("ReachedTarget");
                    }
                    break;
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteTreasurePodOpened(string podId)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(podId)) return;
            TreasurePod[] pods = UnityEngine.Object.FindObjectsOfType<TreasurePod>();
            IsApplyingRemote = true;
            try
            {
                for (int i = 0; i < pods.Length; i++)
                {
                    TreasurePod p = pods[i];
                    if (p != null && p.id == podId)
                    {
                        if (p.CurrState != TreasurePod.State.OPEN)
                        {
                            p.Activate();
                        }
                        break;
                    }
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemotePuzzleSlotFilled(string slotId)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(slotId)) return;

            Dictionary<string, PuzzleSlotModel> slotsDict = SceneContext.Instance.GameModel.AllSlots();
            PuzzleSlotModel sm;
            if (slotsDict != null && slotsDict.TryGetValue(slotId, out sm) && sm != null)
            {
                sm.filled = true;
            }

            PuzzleSlot[] slots = UnityEngine.Object.FindObjectsOfType<PuzzleSlot>();
            IsApplyingRemote = true;
            try
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    PuzzleSlot s = slots[i];
                    if (s != null && s.id == slotId)
                    {
                        s.OnFilledChangedFromModel();
                        break;
                    }
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemotePlortSold(Identifiable.Id id, int count)
        {
            if (!IsInWorld() || SceneContext.Instance.EconomyDirector == null) return;
            IsApplyingRemote = true;
            try
            {
                SceneContext.Instance.EconomyDirector.RegisterSold(id, count);
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteMarketSync(int day, Dictionary<Identifiable.Id, float> saturations)
        {
            if (!IsInWorld() || SceneContext.Instance.EconomyDirector == null || SceneContext.Instance.GameModel == null) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            IsApplyingRemote = true;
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
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteSiloSync(string plotId, SiloStorage.StorageType storageType, int[] slotIds, int[] slotCounts)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(plotId) || slotIds == null || slotCounts == null) return;

            IsApplyingRemote = true;
            try
            {
                bool updatedScene = false;
                SiloStorage[] silos = UnityEngine.Object.FindObjectsOfType<SiloStorage>();
                for (int i = 0; i < silos.Length; i++)
                {
                    SiloStorage s = silos[i];
                    if (s == null || s.type != storageType) continue;
                    if (GetPlotIdForSilo(s) != plotId) continue;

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

                if (!updatedScene)
                {
                    LandPlotModel lpm = SceneContext.Instance.GameModel.GetLandPlotModel(plotId);
                    if (lpm != null && lpm.siloAmmo != null)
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
                IsApplyingRemote = false;
            }
        }

        private static GadgetSite FindGadgetSiteInScene(string siteId)
        {
            if (string.IsNullOrEmpty(siteId)) return null;
            GadgetSite[] sites = UnityEngine.Object.FindObjectsOfType<GadgetSite>();
            for (int i = 0; i < sites.Length; i++)
            {
                if (sites[i] != null && GetGadgetSiteId(sites[i]) == siteId)
                {
                    return sites[i];
                }
            }
            return null;
        }

        private static void ApplyRemoteGadgetPlaced(string siteId, Gadget.Id gadgetId, Quaternion rot)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(siteId) || gadgetId == Gadget.Id.NONE) return;
            if (GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;

            GadgetDefinition def = GameContext.Instance.LookupDirector.GetGadgetDefinition(gadgetId);
            if (def == null || def.prefab == null) return;

            Dictionary<string, GadgetSiteModel> allSites = SceneContext.Instance.GameModel.AllGadgetSites();
            GadgetSiteModel siteModel = null;
            if (allSites != null) allSites.TryGetValue(siteId, out siteModel);

            GadgetSite sceneSite = FindGadgetSiteInScene(siteId);
            if (siteModel == null && sceneSite != null && GadgetSiteModelField != null)
            {
                siteModel = GadgetSiteModelField.GetValue(sceneSite) as GadgetSiteModel;
            }
            if (siteModel == null) return;

            IsApplyingRemote = true;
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
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteGadgetRemoved(string siteId)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(siteId)) return;

            IsApplyingRemote = true;
            try
            {
                GadgetSite sceneSite = FindGadgetSiteInScene(siteId);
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
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteGadgetRotated(string siteId, Quaternion rot)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(siteId)) return;
            GadgetSite sceneSite = FindGadgetSiteInScene(siteId);
            if (sceneSite == null) return;
            GameObject attached = sceneSite.GetAttached();
            if (attached != null)
            {
                attached.transform.rotation = rot;
            }
        }

        private static void ApplyRemoteGadgetsInventory(PacketReader pr)
        {
            if (!IsInWorld()) return;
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

            IsApplyingRemote = true;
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
                IsApplyingRemote = false;
            }
        }

        private static readonly MethodInfo SwitchSetStateForAllMethod =
            AccessTools.Method(typeof(WorldStateMasterSwitch), "SetStateForAll", new Type[] { typeof(SwitchHandler.State), typeof(bool) });

        private static void ApplyRemoteSwitchState(string switchId, SwitchHandler.State state, bool immediate)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(switchId)) return;

            IsApplyingRemote = true;
            try
            {
                WorldStateMasterSwitch[] switches = UnityEngine.Object.FindObjectsOfType<WorldStateMasterSwitch>();
                for (int i = 0; i < switches.Length; i++)
                {
                    WorldStateMasterSwitch sw = switches[i];
                    if (sw != null && sw.id == switchId)
                    {
                        if (SwitchSetStateForAllMethod != null)
                        {
                            SwitchSetStateForAllMethod.Invoke(sw, new object[] { state, immediate });
                        }
                        return;
                    }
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
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteOasisLive(string oasisId)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(oasisId)) return;

            IsApplyingRemote = true;
            try
            {
                Oasis[] oases = UnityEngine.Object.FindObjectsOfType<Oasis>();
                for (int i = 0; i < oases.Length; i++)
                {
                    Oasis o = oases[i];
                    if (o != null && o.id == oasisId)
                    {
                        if (!o.IsLive())
                        {
                            o.SetLive(false);
                        }
                        break;
                    }
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteFeederSpeed(string plotId, SlimeFeeder.FeedSpeed speed)
        {
            if (!IsInWorld() || string.IsNullOrEmpty(plotId)) return;

            IsApplyingRemote = true;
            try
            {
                SlimeFeeder[] feeders = UnityEngine.Object.FindObjectsOfType<SlimeFeeder>();
                for (int i = 0; i < feeders.Length; i++)
                {
                    SlimeFeeder f = feeders[i];
                    if (f == null) continue;
                    LandPlotLocation loc = f.GetComponentInParent<LandPlotLocation>();
                    if (loc != null && loc.id == plotId)
                    {
                        f.SetFeederSpeed(speed);
                        break;
                    }
                }

                LandPlotModel lpm = SceneContext.Instance.GameModel.GetLandPlotModel(plotId);
                if (lpm != null)
                {
                    lpm.feederCycleSpeed = speed;
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }

        private static void ApplyRemoteFastForward(double fastForwardUntil)
        {
            if (!IsInWorld() || SceneContext.Instance.TimeDirector == null) return;
            IsApplyingRemote = true;
            try
            {
                if (!SceneContext.Instance.TimeDirector.IsFastForwarding())
                {
                    SceneContext.Instance.TimeDirector.FastForwardTo(fastForwardUntil);
                }
            }
            finally
            {
                IsApplyingRemote = false;
            }
        }
    }
}
