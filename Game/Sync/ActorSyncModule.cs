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

        public static long GetNextActorId()
        {
            if (SceneContext.Instance == null || SceneContext.Instance.GameModel == null || GameModelNextActorIdField == null) return 0;
            try
            {
                object val = GameModelNextActorIdField.GetValue(SceneContext.Instance.GameModel);
                if (val is long) return (long)val;
            }
            catch { }
            return 0;
        }

        public static void SyncClientNextActorId(long hostNextActorId)
        {
            if (hostNextActorId <= 0 || SceneContext.Instance == null || SceneContext.Instance.GameModel == null || GameModelNextActorIdField == null) return;
            try
            {
                object val = GameModelNextActorIdField.GetValue(SceneContext.Instance.GameModel);
                if (val is long)
                {
                    long cur = (long)val;
                    if (hostNextActorId > cur)
                    {
                        GameModelNextActorIdField.SetValue(SceneContext.Instance.GameModel, hostNextActorId);
                    }
                }
            }
            catch { }
        }

        private static readonly MethodInfo BreakOpenMethod = AccessTools.Method(typeof(BreakOnImpactBase), "BreakOpen");
        private static readonly FieldInfo ActorModelTransformField = AccessTools.Field(typeof(ActorModel), "transform");
        private static readonly FieldInfo IdentifiableModelField = AccessTools.Field(typeof(Identifiable), "model");
        private static readonly FieldInfo RegionMemberHibernatingField = AccessTools.Field(typeof(RegionMember), "hibernating");
        private static readonly FieldInfo SlimeFaceCurrStateField = AccessTools.Field(typeof(SlimeFaceAnimator), "currState");
        private static readonly FieldInfo SlimeFaceStateExprField = AccessTools.Field(AccessTools.Inner(typeof(SlimeFaceAnimator), "State"), "facialExpression");

        public static ActorModel SafeGetActorModel(GameModel gm, long actorId)
        {
            if (gm == null || actorId <= 0) return null;
            Dictionary<long, ActorModel> all = gm.AllActors();
            ActorModel am;
            return (all != null && all.TryGetValue(actorId, out am)) ? am : null;
        }

        public static long SafeGetActorId(GameObject go)
        {
            if (go == null) return 0;
            return SafeGetActorId(go.GetComponent<Identifiable>());
        }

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
        private const int MaxActorsPerUdpBatch = 75;
        private const int MaxUdpBatchPayloadBytes = 1120;
        private const float MaxQuantizedAxisOffset = 81.5f;
        private const byte BatchFlagHasResState = 1 << 0;
        private const byte BatchFlagHasScale = 1 << 1;
        private const byte BatchFlagSlimeHappy = 1 << 2;
        private const byte BatchFlagHasSlimeEmotions = 1 << 3;
        private const byte SlimeDefaultHappyState = (byte)(0x80 | ((int)SlimeFace.SlimeExpression.Happy & 0x1F));

        private struct BatchSendEntry
        {
            public ActorModel Model;
            public Vector3 Pos;
            public Quaternion Rot;
            public float Scale;
            public byte ResState;
            public bool SendEmotions;
            public byte HungerByte;
            public byte AgitationByte;
            public byte FearByte;
            public RegionRegistry.RegionSetId RegionSet;
            public int PlayerIdx;
        }

        private struct PlayerRegionPos
        {
            public Vector3 Pos;
            public RegionRegistry.RegionSetId RegionSetId;
        }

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
            public byte HungerByte;
            public byte AgitationByte;
            public byte FearByte;
            public float ZeroEmotionsUntil;
            public float LastSentTime;
        }

        private sealed class OwnerRecord
        {
            public int PeerId;
            public float LastHeartbeat;
            public bool GravitySaved;
            public bool HadGravity;
            public bool BehaviorBlocked;
            public SlimeSubbehaviourPlexer BlockedPlexer;
            public bool HasTarget;
            public Vector3 TargetPos;
            public Quaternion TargetRot;
        }

        private readonly Dictionary<long, GameObject> _remoteActorsByHostId = new Dictionary<long, GameObject>();
        private readonly Dictionary<int, long> _instanceIdToHostId = new Dictionary<int, long>();
        private readonly Dictionary<long, float> _pendingDestroyIds = new Dictionary<long, float>();
        private readonly HashSet<long> _deferredRemoteDestroys = new HashSet<long>();
        private readonly List<PuppetActor> _clientPuppets = new List<PuppetActor>(256);

        private readonly Dictionary<long, GameObject> _hostActorsById = new Dictionary<long, GameObject>();
        private readonly Dictionary<long, SlimeFaceAnimator> _hostFaceAnimators = new Dictionary<long, SlimeFaceAnimator>();
        private readonly Dictionary<long, PuppetActor> _remotePuppetsByHostId = new Dictionary<long, PuppetActor>();
        private readonly Dictionary<long, RegionMember> _remoteRegionMembersByHostId = new Dictionary<long, RegionMember>();
        private static readonly Func<RegionMember, bool> RegionMemberHibernatingGet =
            Patches.EngineOptimizationPatches.CreateFieldGetter<RegionMember, bool>("hibernating");
        private readonly Dictionary<long, SentState> _lastSentActorStates = new Dictionary<long, SentState>();
        private readonly Dictionary<long, OwnerRecord> _actorOwners = new Dictionary<long, OwnerRecord>();
        private readonly Dictionary<long, float> _recentlyReleasedOwners = new Dictionary<long, float>();
        private readonly List<int> _cleanupInstanceIds = new List<int>(64);

        // Pre-allocated scratch buffers to avoid GC pressure at 15 Hz
        private readonly List<long> _cleanupIds = new List<long>(64);
        private readonly List<ActorDistPair> _candidatesBuffer = new List<ActorDistPair>(256);
        private readonly List<ActorModel> _toSendBuffer = new List<ActorModel>(128);
        private readonly List<int> _selectedPlayerIdxBuffer = new List<int>(256);
        private readonly List<BatchSendEntry> _batchSendEntries = new List<BatchSendEntry>(256);
        private readonly List<PlayerRegionPos> _playerPosBuffer = new List<PlayerRegionPos>(16);
        private readonly List<int> _perPlayerSelectedCount = new List<int>(16);
        private readonly List<bool> _candidateSelectedFlags = new List<bool>(256);
        private List<Region> _clientWakeRegionsBuffer = new List<Region>(8);
        private readonly List<GameObject> _clearActorsScratch = new List<GameObject>(256);
        private readonly Dictionary<long, float> _missingSpawnQueryCooldowns = new Dictionary<long, float>();
        private readonly List<long> _missingSpawnQueryBatch = new List<long>(32);

        private float _nextActorBatchTime;
        private bool _pendingClientSpawnHasEmotions;
        private float _pendingClientSpawnHunger;
        private float _pendingClientSpawnAgitation;
        private float _pendingClientSpawnFear;

        public int IndexedRemoteActorCount { get { return _remoteActorsByHostId.Count; } }

        public void Reset()
        {
            // Restore native AI/gravity state on Host actors that were owned by remote clients
            if (_actorOwners.Count > 0)
            {
                foreach (KeyValuePair<long, OwnerRecord> kv in _actorOwners)
                {
                    ReleaseHostOwnershipLocks(kv.Key, kv.Value);
                }
            }

            // Restore physics defaults on any tracked client puppets
            for (int i = 0; i < _clientPuppets.Count; i++)
            {
                PuppetActor p = _clientPuppets[i];
                if (p != null)
                {
                    p.IsRegisteredInSyncLoop = false;
                    p.RestorePhysicsDefaults();
                }
            }
            _clientPuppets.Clear();

            _remoteActorsByHostId.Clear();
            _instanceIdToHostId.Clear();
            _pendingDestroyIds.Clear();
            _deferredRemoteDestroys.Clear();
            _hostActorsById.Clear();
            _hostFaceAnimators.Clear();
            _remotePuppetsByHostId.Clear();
            _remoteRegionMembersByHostId.Clear();
            _lastSentActorStates.Clear();
            _actorOwners.Clear();
            _recentlyReleasedOwners.Clear();
            _cleanupInstanceIds.Clear();
            _cleanupIds.Clear();
            _candidatesBuffer.Clear();
            _toSendBuffer.Clear();
            _selectedPlayerIdxBuffer.Clear();
            _batchSendEntries.Clear();
            _playerPosBuffer.Clear();
            _perPlayerSelectedCount.Clear();
            _candidateSelectedFlags.Clear();
            if (_clientWakeRegionsBuffer != null) _clientWakeRegionsBuffer.Clear();
            _clearActorsScratch.Clear();
            _missingSpawnQueryCooldowns.Clear();
            _missingSpawnQueryBatch.Clear();
            _pendingClientSpawnHasEmotions = false;
        }

        public void ClearClientActorsMap()
        {
            for (int i = 0; i < _clientPuppets.Count; i++)
            {
                PuppetActor p = _clientPuppets[i];
                if (p != null) p.IsRegisteredInSyncLoop = false;
            }
            _clientPuppets.Clear();
            _remoteActorsByHostId.Clear();
            _remotePuppetsByHostId.Clear();
            _remoteRegionMembersByHostId.Clear();
            _instanceIdToHostId.Clear();
        }

        /// <summary>
        /// In-place transition from Client puppet mode to authoritative Host simulation
        /// without reloading the scene: restores native physics/AI on all actors and populates _hostActorsById.
        /// </summary>
        public void PromoteClientActorsToHostAuthority()
        {
            for (int i = 0; i < _clientPuppets.Count; i++)
            {
                PuppetActor p = _clientPuppets[i];
                if (p != null)
                {
                    p.IsRegisteredInSyncLoop = false;
                    p.RestorePhysicsDefaults();
                    UnityEngine.Object.Destroy(p);
                }
            }
            foreach (KeyValuePair<long, GameObject> kv in _remoteActorsByHostId)
            {
                if (kv.Value == null) continue;
                PuppetActor p = kv.Value.GetComponent<PuppetActor>();
                if (p != null)
                {
                    p.IsRegisteredInSyncLoop = false;
                    p.RestorePhysicsDefaults();
                    UnityEngine.Object.Destroy(p);
                }
            }

            _clientPuppets.Clear();
            _remoteActorsByHostId.Clear();
            _remotePuppetsByHostId.Clear();
            _remoteRegionMembersByHostId.Clear();
            _instanceIdToHostId.Clear();
            _pendingDestroyIds.Clear();
            _deferredRemoteDestroys.Clear();
            _missingSpawnQueryCooldowns.Clear();
            _missingSpawnQueryBatch.Clear();
            _lastSentActorStates.Clear();
            _actorOwners.Clear();
            _recentlyReleasedOwners.Clear();
            _cleanupInstanceIds.Clear();
            _hostActorsById.Clear();

            RebuildHostActorCacheIfEmpty();
            Plugin.Log.LogInfo("[SRMP] Actores promovidos a autoridad Host en caliente: " + _hostActorsById.Count);
        }

        public void Tick(NetworkManager net, float now)
        {
            if (SessionAuthority.IsClientMode)
            {
                ExpirePendingDestroys(now);
                TickClientPuppets(Time.deltaTime, now);
            }

            if (SessionAuthority.IsLocalAuthority)
            {
                ExpireStaleOwners(now);
                TickHostOwnedActors(Time.deltaTime);

                if (Plugin.Instance != null && Plugin.Instance.SyncActors.Value && now >= _nextActorBatchTime)
                {
                    _nextActorBatchTime = now + 0.066f; // ~15 Hz
                    SendNearbyActorBatch(net, now);
                }
            }
        }

        private void TickClientPuppets(float dt, float now)
        {
            if (_clientPuppets.Count == 0) return;
            if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null && GameContext.Instance.AutoSaveDirector.IsLoadingGame())
            {
                return;
            }

            for (int i = _clientPuppets.Count - 1; i >= 0; i--)
            {
                PuppetActor p = _clientPuppets[i];
                if (p == null)
                {
                    int last = _clientPuppets.Count - 1;
                    _clientPuppets[i] = _clientPuppets[last];
                    _clientPuppets.RemoveAt(last);
                    continue;
                }
                if (!p.gameObject.activeInHierarchy || !p.enabled) continue;
                p.TickPuppet(dt, now);
            }
        }

        private static bool IsActorHibernated(GameObject go)
        {
            if (go == null) return true;
            if (!go.activeInHierarchy) return true;
            if (RegionMemberHibernatingField != null)
            {
                RegionMember rm = go.GetComponent<RegionMember>();
                if (rm != null)
                {
                    object val = RegionMemberHibernatingField.GetValue(rm);
                    if (val is bool && (bool)val) return true;
                }
            }
            return false;
        }

        private void SyncClientPuppetRegionWake(long hostActorId, GameObject go, RegionRegistry.RegionSetId regSet, Vector3 pos, Quaternion rot)
        {
            if (go == null) return;
            bool inactive = !go.activeInHierarchy;
            RegionMember rm;
            if (!_remoteRegionMembersByHostId.TryGetValue(hostActorId, out rm))
            {
                rm = go.GetComponent<RegionMember>();
                _remoteRegionMembersByHostId[hostActorId] = rm;
            }
            bool hibernating = (rm != null && RegionMemberHibernatingGet != null) && RegionMemberHibernatingGet(rm);
            if (!inactive && !hibernating) return;

            RegionRegistry reg = SceneContext.Instance != null ? SceneContext.Instance.RegionRegistry : null;
            if (reg == null || rm == null) return;

            RegionRegistry.RegionSetId targetSet = SanitizeRegionSet(regSet);
            if (!reg.IsCurrRegionSet(targetSet)) return;

            go.transform.position = pos;
            go.transform.rotation = rot;

            if (_clientWakeRegionsBuffer == null) _clientWakeRegionsBuffer = new List<Region>(8);
            _clientWakeRegionsBuffer.Clear();
            reg.GetContaining(targetSet, ref _clientWakeRegionsBuffer, pos);
            if (_clientWakeRegionsBuffer == null || _clientWakeRegionsBuffer.Count == 0) return;

            bool shouldBeAwake = false;
            bool shouldBeUnproxied = false;
            for (int i = 0; i < _clientWakeRegionsBuffer.Count; i++)
            {
                Region r = _clientWakeRegionsBuffer[i];
                if (r == null) continue;
                if (!r.Proxied) shouldBeUnproxied = true;
                if (!r.Hibernated) shouldBeAwake = true;
            }

            if (shouldBeUnproxied && !go.activeSelf)
            {
                go.SetActive(true);
            }
            if (shouldBeAwake || shouldBeUnproxied)
            {
                rm.UpdateRegionMembership(true);
                PuppetActor puppet = go.GetComponent<PuppetActor>();
                if (puppet != null && !puppet.enabled && !IsActorHibernated(go))
                {
                    puppet.enabled = true;
                }
            }
        }

        public void IndexLoadedClientActors()
        {
            ClearClientActorsMap();

            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            Dictionary<long, ActorModel> allActors = gm != null ? gm.AllActors() : null;
            if (allActors != null && ActorModelTransformField != null)
            {
                _clearActorsScratch.Clear();
                // Indexes even currently hibernated/inactive actors in O(N_models) with zero scene scans
                foreach (KeyValuePair<long, ActorModel> kv in allActors)
                {
                    ActorModel am = kv.Value;
                    if (am == null || am.actorId <= 0 || !WorldSyncController.IsSyncableIdent(am.ident)) continue;
                    Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                    if (tr == null || tr.gameObject == null) continue;

                    if (_deferredRemoteDestroys.Contains(am.actorId))
                    {
                        _clearActorsScratch.Add(tr.gameObject);
                        continue;
                    }
                    AttachPuppetComponent(am.actorId, tr.gameObject, tr.position, tr.rotation);
                }

                if (_clearActorsScratch.Count > 0)
                {
                    WorldSyncController.BeginApplyingRemote();
                    try
                    {
                        for (int i = 0; i < _clearActorsScratch.Count; i++)
                        {
                            GameObject staleGo = _clearActorsScratch[i];
                            if (staleGo != null)
                            {
                                Destroyer.DestroyActor(staleGo, "SRMP.DeferredRemoteDestroy", true);
                            }
                        }
                    }
                    finally
                    {
                        _clearActorsScratch.Clear();
                        WorldSyncController.EndApplyingRemote();
                    }
                }
                _deferredRemoteDestroys.Clear();
                return;
            }

            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                Identifiable idComp = all[i];
                if (idComp == null || idComp.gameObject == null) continue;
                if (!WorldSyncController.IsSyncableIdent(idComp.id)) continue;

                long actorId = SafeGetActorId(idComp);
                if (actorId > 0)
                {
                    if (_deferredRemoteDestroys.Contains(actorId))
                    {
                        WorldSyncController.DestroyTempClientObject(idComp.gameObject);
                        continue;
                    }
                    AttachPuppetComponent(actorId, idComp.gameObject, idComp.transform.position, idComp.transform.rotation);
                }
            }
            _deferredRemoteDestroys.Clear();
        }

        public void AttachPuppetComponent(long hostActorId, GameObject go, Vector3 pos, Quaternion rot)
        {
            bool hibernated = IsActorHibernated(go);

            PuppetActor puppet = go.GetComponent<PuppetActor>();
            if (puppet == null) puppet = go.AddComponent<PuppetActor>();
            puppet.HostActorId = hostActorId;
            puppet.SetTarget(pos, rot);
            if (!hibernated)
            {
                puppet.SetLocalOwnership(false);
            }
            if (!puppet.IsRegisteredInSyncLoop)
            {
                puppet.IsRegisteredInSyncLoop = true;
                _clientPuppets.Add(puppet);
            }

            if (!hibernated)
            {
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
            }

            _remoteActorsByHostId[hostActorId] = go;
            _instanceIdToHostId[go.GetInstanceID()] = hostActorId;
        }

        public void RegisterOrDeduplicateClientActor(long actorId, Identifiable.Id ident, GameObject go)
        {
            if (go == null || actorId <= 0 || !WorldSyncController.IsSyncableIdent(ident)) return;

            // When ActorSync is active on Client, every valid syncable actor must come from either
            // save-load (IsLoadingGame) or an authoritative Host packet (IsApplyingRemote).
            // Any other local instantiation (SpawnerTrigger, DirectedActorSpawner, etc.) is a client-only phantom.
            if (Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
            {
                WorldSyncController.DestroyTempClientObject(go);
                return;
            }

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
            long actorId = SafeGetActorId(go);
            return actorId > 0 && _actorOwners.ContainsKey(actorId);
        }

        public bool IsMappedRemoteActor(GameObject obj)
        {
            return obj != null && _instanceIdToHostId.ContainsKey(obj.GetInstanceID());
        }

        public GameObject GetRemoteActorByHostId(long hostActorId)
        {
            if (hostActorId <= 0) return null;
            GameObject go;
            if (_remoteActorsByHostId.TryGetValue(hostActorId, out go) && go != null)
            {
                return go;
            }
            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            if (gm != null && ActorModelTransformField != null)
            {
                ActorModel am = SafeGetActorModel(gm, hostActorId);
                if (am != null)
                {
                    Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                    if (tr != null && tr.gameObject != null) return tr.gameObject;
                }
            }
            return null;
        }

        public GameObject GetHostActorById(long hostActorId)
        {
            return FindHostActorById(hostActorId);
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
                long actorId = _cleanupIds[i];
                OwnerRecord rec;
                if (_actorOwners.TryGetValue(actorId, out rec))
                {
                    ReleaseHostOwnershipLocks(actorId, rec);
                    _actorOwners.Remove(actorId);
                }
            }
        }

        public void RebuildHostActorCacheIfEmpty()
        {
            if (_hostActorsById.Count > 0) return;
            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            Dictionary<long, ActorModel> allActors = gm != null ? gm.AllActors() : null;
            if (allActors != null && ActorModelTransformField != null)
            {
                foreach (KeyValuePair<long, ActorModel> kv in allActors)
                {
                    ActorModel am = kv.Value;
                    if (am == null || am.actorId <= 0) continue;
                    Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                    if (tr != null && tr.gameObject != null)
                    {
                        _hostActorsById[am.actorId] = tr.gameObject;
                    }
                }
                return;
            }

            Identifiable[] all = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == null || all[i].gameObject == null) continue;
                long id = SafeGetActorId(all[i]);
                if (id > 0) _hostActorsById[id] = all[i].gameObject;
            }
        }

        private void EvaluateCandidateActor(ActorModel am, int playerCount, float maxDistSqr)
        {
            if (am == null || !WorldSyncController.IsSyncableIdent(am.ident)) return;

            RegionRegistry.RegionSetId actorReg = am.currRegionSetId == RegionRegistry.RegionSetId.UNSET
                ? RegionRegistry.RegionSetId.HOME
                : am.currRegionSetId;
            Vector3 actorPos = am.GetPos();
            float minD2 = float.MaxValue;
            int bestPlayerIdx = -1;
            for (int i = 0; i < playerCount; i++)
            {
                if (_playerPosBuffer[i].RegionSetId != actorReg) continue;
                float d2 = (actorPos - _playerPosBuffer[i].Pos).sqrMagnitude;
                if (d2 < minD2)
                {
                    minD2 = d2;
                    bestPlayerIdx = i;
                }
            }

            if (bestPlayerIdx >= 0 && minD2 <= maxDistSqr)
            {
                _candidatesBuffer.Add(new ActorDistPair { Model = am, DistSqr = minD2, PlayerIdx = bestPlayerIdx });
            }
        }

        public void FillSortedNearbyActors(NetworkManager net, string instanceId, float maxDistSqr, int maxCount, List<ActorModel> outActors)
        {
            outActors.Clear();
            _selectedPlayerIdxBuffer.Clear();
            _candidatesBuffer.Clear();
            _playerPosBuffer.Clear();

            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            if (gm == null) return;

            string normInst = SessionIdentity.NormalizeInstanceId(instanceId);
            if (SessionIdentity.LocalInstanceId == normInst && SceneContext.Instance.Player != null)
            {
                RegionRegistry.RegionSetId localReg = SceneContext.Instance.RegionRegistry != null
                    ? SanitizeRegionSet(SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId())
                    : RegionRegistry.RegionSetId.HOME;
                _playerPosBuffer.Add(new PlayerRegionPos
                {
                    Pos = SceneContext.Instance.Player.transform.position,
                    RegionSetId = localReg
                });
            }

            foreach (RemotePlayerInfo rp in net.RemotePlayers)
            {
                if (SessionIdentity.NormalizeInstanceId(rp.InstanceId) == normInst)
                {
                    RegionRegistry.RegionSetId rpReg = SanitizeRegionSet((RegionRegistry.RegionSetId)rp.RegionSetId);
                    _playerPosBuffer.Add(new PlayerRegionPos
                    {
                        Pos = rp.Position,
                        RegionSetId = rpReg
                    });
                }
            }

            int playerCount = _playerPosBuffer.Count;
            if (playerCount == 0) return;

            // Scan GameModel.AllActors() directly (~500-1500 models, <0.05ms, zero GC)
            // so airborne, corral-edge, freshly-spawned, and modded slimes outside Region.bounds are never missed.
            Dictionary<long, ActorModel> allActors = gm.AllActors();
            if (allActors == null || allActors.Count == 0) return;

            foreach (ActorModel am in allActors.Values)
            {
                EvaluateCandidateActor(am, playerCount, maxDistSqr);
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
                    _selectedPlayerIdxBuffer.Add(_candidatesBuffer[i].PlayerIdx);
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
                    _selectedPlayerIdxBuffer.Add(pIdx);
                }
            }

            for (int i = 0; i < totalCandidates && outActors.Count < maxCount; i++)
            {
                if (!_candidateSelectedFlags[i])
                {
                    outActors.Add(_candidatesBuffer[i].Model);
                    _selectedPlayerIdxBuffer.Add(_candidatesBuffer[i].PlayerIdx);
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

        private byte EncodeSlimeVisualState(SlimeModel sm, Transform tr)
        {
            SlimeFace.SlimeExpression expr = SlimeFace.SlimeExpression.Happy;
            bool gotLiveExpr = false;

            if (tr != null && SlimeFaceCurrStateField != null && SlimeFaceStateExprField != null)
            {
                SlimeFaceAnimator sfa = null;
                if (sm != null && sm.actorId > 0)
                {
                    if (!_hostFaceAnimators.TryGetValue(sm.actorId, out sfa))
                    {
                        sfa = tr.GetComponent<SlimeFaceAnimator>();
                        _hostFaceAnimators[sm.actorId] = sfa;
                    }
                }
                else
                {
                    sfa = tr.GetComponent<SlimeFaceAnimator>();
                }
                if (sfa != null)
                {
                    object stateObj = SlimeFaceCurrStateField.GetValue(sfa);
                    if (stateObj != null)
                    {
                        object exprObj = SlimeFaceStateExprField.GetValue(stateObj);
                        if (exprObj is SlimeFace.SlimeExpression)
                        {
                            expr = (SlimeFace.SlimeExpression)exprObj;
                            gotLiveExpr = true;
                        }
                    }
                }
            }

            bool isFeral = sm != null && sm.isFeral;
            bool isGlitch = sm != null && sm.isGlitch;

            if (!gotLiveExpr && sm != null)
            {
                if (isFeral) expr = SlimeFace.SlimeExpression.Feral;
                else if (isGlitch) expr = SlimeFace.SlimeExpression.Glitch;
                else if (sm.emotionAgitation != null && sm.emotionAgitation.currVal > 0.9f) expr = SlimeFace.SlimeExpression.Angry;
                else if (sm.emotionHunger != null && sm.emotionHunger.currVal > 0.99f) expr = SlimeFace.SlimeExpression.Starving;
                else if (sm.emotionHunger != null && sm.emotionHunger.currVal > 0.666f) expr = SlimeFace.SlimeExpression.Hungry;
                else if (sm.emotionFear != null && sm.emotionFear.currVal > 0.6f) expr = SlimeFace.SlimeExpression.Scared;
            }

            // Bit 7 (0x80) marks Slime visual state; bits 0..4 = SlimeExpression (0..20); bit 5 = Feral; bit 6 = Glitch
            int packed = 0x80 | (((int)expr) & 0x1F) | (isFeral ? 0x20 : 0) | (isGlitch ? 0x40 : 0);
            if (packed == 255) packed = 0x80 | ((int)SlimeFace.SlimeExpression.Happy & 0x1F);
            return (byte)packed;
        }

        private static byte EncodeEmotionByte(float val)
        {
            int b = Mathf.Clamp(Mathf.RoundToInt(val * 255f), 0, 255);
            // Preserve vanilla SlimeEmotions expression cutoffs across 8-bit quantization
            if (val > 0.99f && b < 253) b = 253;
            else if (val > 0.9f && b < 230) b = 230;
            else if (val > 0.666f && b < 170) b = 170;
            else if (val > 0.6f && b < 154) b = 154;
            return (byte)b;
        }

        private static float DecodeEmotionByte(byte b)
        {
            return b / 255f;
        }

        private void GetHostActorResourceState(
            ActorModel am,
            Transform tr,
            out float scale,
            out byte resState,
            out bool hasSlimeEmotions,
            out byte hungerByte,
            out byte agitationByte,
            out byte fearByte)
        {
            scale = (tr != null) ? tr.localScale.x : 1f;
            resState = 255;
            hasSlimeEmotions = false;
            hungerByte = 0;
            agitationByte = 0;
            fearByte = 0;

            ProduceModel pm = am as ProduceModel;
            if (pm != null)
            {
                resState = (byte)pm.state;
                return;
            }

            SlimeModel sm = am as SlimeModel;
            if (sm != null)
            {
                resState = EncodeSlimeVisualState(sm, tr);
                hasSlimeEmotions = true;
                hungerByte = sm.emotionHunger != null ? EncodeEmotionByte(sm.emotionHunger.currVal) : (byte)0;
                agitationByte = sm.emotionAgitation != null ? EncodeEmotionByte(sm.emotionAgitation.currVal) : (byte)0;
                fearByte = sm.emotionFear != null ? EncodeEmotionByte(sm.emotionFear.currVal) : (byte)0;
                return;
            }

            // When ActorModel is present and neither ProduceModel nor SlimeModel (plorts, chickens, crates, toys, echoes),
            // skip GetComponent<ResourceCycle>/GetComponent<SlimeFaceAnimator> completely at 15 Hz.
            if (am == null && tr != null)
            {
                ResourceCycle rc = tr.GetComponent<ResourceCycle>();
                if (rc != null)
                {
                    resState = (byte)PuppetActor.GetResourceState(rc);
                    return;
                }
                if (tr.GetComponent<SlimeFaceAnimator>() != null)
                {
                    resState = EncodeSlimeVisualState(null, tr);
                }
            }
        }

        private static byte ComputeBatchFlags(float scale, byte resState, bool sendEmotions)
        {
            byte flags = 0;
            if (Mathf.Abs(scale - 1f) > 0.005f) flags |= BatchFlagHasScale;
            if (resState == SlimeDefaultHappyState) flags |= BatchFlagSlimeHappy;
            else if (resState != 255) flags |= BatchFlagHasResState;
            if (sendEmotions) flags |= BatchFlagHasSlimeEmotions;
            return flags;
        }

        private static int EstimateCompressedEntryBytes(long actorId, byte flags)
        {
            int size = PacketWriter.GetVarUInt64Size(actorId > 0 ? (ulong)actorId : 0UL);
            size += 1 + 6 + 4; // flags + quantized offset (3*int16) + smallest-three quat (uint32)
            if ((flags & BatchFlagHasScale) != 0) size += 2;
            if ((flags & BatchFlagHasResState) != 0) size += 1;
            if ((flags & BatchFlagHasSlimeEmotions) != 0) size += 3;
            return size;
        }

        private static bool FitsQuantizedOrigin(Vector3 pos, Vector3 origin)
        {
            return Mathf.Abs(pos.x - origin.x) <= MaxQuantizedAxisOffset
                && Mathf.Abs(pos.y - origin.y) <= MaxQuantizedAxisOffset
                && Mathf.Abs(pos.z - origin.z) <= MaxQuantizedAxisOffset;
        }

        private void SendNearbyActorBatch(NetworkManager net, float now)
        {
            string instanceId = SessionIdentity.LocalInstanceId;
            FillSortedNearbyActors(net, instanceId, 80f * 80f, 260, _toSendBuffer);
            if (_toSendBuffer.Count == 0) return;

            _batchSendEntries.Clear();
            for (int i = 0; i < _toSendBuffer.Count; i++)
            {
                ActorModel am = _toSendBuffer[i];
                if (am == null || am.actorId <= 0) continue;

                Vector3 pos = am.GetPos();
                Quaternion rot = am.GetRot();
                float scale;
                byte resState;
                bool hasSlimeEmotions;
                byte hungerByte;
                byte agitationByte;
                byte fearByte;
                Transform tr = GetHostActorTransform(am);
                GetHostActorResourceState(am, tr, out scale, out resState, out hasSlimeEmotions, out hungerByte, out agitationByte, out fearByte);

                SentState prev;
                bool hasPrev = _lastSentActorStates.TryGetValue(am.actorId, out prev);

                bool emotionsChanged = hasSlimeEmotions && (!hasPrev
                    || Math.Abs(hungerByte - prev.HungerByte) >= 4
                    || Math.Abs(agitationByte - prev.AgitationByte) >= 4
                    || Math.Abs(fearByte - prev.FearByte) >= 4
                    || ((hungerByte == 0) != (prev.HungerByte == 0))
                    || ((agitationByte == 0) != (prev.AgitationByte == 0))
                    || ((fearByte == 0) != (prev.FearByte == 0)));

                float zeroEmotionsUntil = 0f;
                bool hasNonZeroEmotions = hungerByte != 0 || agitationByte != 0 || fearByte != 0;
                if (hasSlimeEmotions && !hasNonZeroEmotions && hasPrev)
                {
                    bool prevHadNonZero = prev.HungerByte != 0 || prev.AgitationByte != 0 || prev.FearByte != 0;
                    if (prevHadNonZero) zeroEmotionsUntil = now + 2.0f;
                    else if (now < prev.ZeroEmotionsUntil) zeroEmotionsUntil = prev.ZeroEmotionsUntil;
                }
                bool sendEmotions = hasSlimeEmotions && (hasNonZeroEmotions || now < zeroEmotionsUntil);

                bool moved = !hasPrev
                    || (pos - prev.Pos).sqrMagnitude > 0.002f
                    || Quaternion.Angle(rot, prev.Rot) > 1.5f
                    || Mathf.Abs(scale - prev.Scale) > 0.02f
                    || resState != prev.ResState
                    || emotionsChanged
                    || (now - prev.LastSentTime) >= 0.9f;

                if (moved)
                {
                    RegionRegistry.RegionSetId regSet = am.currRegionSetId == RegionRegistry.RegionSetId.UNSET
                        ? RegionRegistry.RegionSetId.HOME
                        : am.currRegionSetId;
                    int pIdx = (i < _selectedPlayerIdxBuffer.Count) ? _selectedPlayerIdxBuffer[i] : 0;

                    _batchSendEntries.Add(new BatchSendEntry
                    {
                        Model = am,
                        Pos = pos,
                        Rot = rot,
                        Scale = scale,
                        ResState = resState,
                        SendEmotions = sendEmotions,
                        HungerByte = hungerByte,
                        AgitationByte = agitationByte,
                        FearByte = fearByte,
                        RegionSet = regSet,
                        PlayerIdx = pIdx
                    });

                    _lastSentActorStates[am.actorId] = new SentState
                    {
                        Pos = pos,
                        Rot = rot,
                        Scale = scale,
                        ResState = resState,
                        HungerByte = hungerByte,
                        AgitationByte = agitationByte,
                        FearByte = fearByte,
                        ZeroEmotionsUntil = zeroEmotionsUntil,
                        LastSentTime = now
                    };
                }
            }

            int totalToSend = _batchSendEntries.Count;
            if (totalToSend == 0) return;

            // Group contiguous entries by (RegionSet, PlayerIdx) so each sub-batch shares 1 RegionSetId header and 1 spatial origin
            if (totalToSend > 1)
            {
                _batchSendEntries.Sort(delegate (BatchSendEntry a, BatchSendEntry b)
                {
                    int c = ((int)a.RegionSet).CompareTo((int)b.RegionSet);
                    if (c != 0) return c;
                    return a.PlayerIdx.CompareTo(b.PlayerIdx);
                });
            }

            int headerFixedBytes = 2 + (instanceId != null ? instanceId.Length : 0) + 1 + 12 + 1;
            int idx = 0;
            while (idx < totalToSend)
            {
                BatchSendEntry first = _batchSendEntries[idx];
                RegionRegistry.RegionSetId batchReg = first.RegionSet;
                int batchPlayerIdx = first.PlayerIdx;

                Vector3 origin = (batchPlayerIdx >= 0 && batchPlayerIdx < _playerPosBuffer.Count && FitsQuantizedOrigin(first.Pos, _playerPosBuffer[batchPlayerIdx].Pos))
                    ? _playerPosBuffer[batchPlayerIdx].Pos
                    : first.Pos;

                int end = idx;
                int byteCount = headerFixedBytes;
                while (end < totalToSend && (end - idx) < MaxActorsPerUdpBatch)
                {
                    BatchSendEntry e = _batchSendEntries[end];
                    if (e.RegionSet != batchReg || !FitsQuantizedOrigin(e.Pos, origin))
                    {
                        break;
                    }
                    byte flags = ComputeBatchFlags(e.Scale, e.ResState, e.SendEmotions);
                    int entryBytes = EstimateCompressedEntryBytes(e.Model.actorId, flags);
                    if (end > idx && (byteCount + entryBytes) > MaxUdpBatchPayloadBytes)
                    {
                        break;
                    }
                    byteCount += entryBytes;
                    end++;
                }

                int batchCount = end - idx;
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteString(instanceId);
                    pw.WriteSByte((sbyte)batchReg);
                    pw.WriteVector3(origin);
                    pw.WriteByte((byte)batchCount);

                    for (int i = idx; i < end; i++)
                    {
                        BatchSendEntry e = _batchSendEntries[i];
                        byte flags = ComputeBatchFlags(e.Scale, e.ResState, e.SendEmotions);
                        pw.WriteVarUInt64((ulong)e.Model.actorId);
                        pw.WriteByte(flags);
                        pw.WriteQuantizedOffset(e.Pos, origin);
                        pw.WriteCompressedQuaternion(e.Rot);
                        if ((flags & BatchFlagHasScale) != 0)
                        {
                            pw.WriteUInt16((ushort)Mathf.Clamp(Mathf.RoundToInt(e.Scale * 1000f), 0, 65535));
                        }
                        if ((flags & BatchFlagHasResState) != 0)
                        {
                            pw.WriteByte(e.ResState);
                        }
                        if ((flags & BatchFlagHasSlimeEmotions) != 0)
                        {
                            pw.WriteByte(e.HungerByte);
                            pw.WriteByte(e.AgitationByte);
                            pw.WriteByte(e.FearByte);
                        }
                    }

                    net.SendUnreliable(PacketType.ActorStateBatch, pw.ToArray(), -1);
                }

                idx = end;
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
            RequestHostSpawnActor(ident, reg, pos, rot, vel, false, 0f, 0f, 0f);
        }

        public void RequestHostSpawnActor(
            Identifiable.Id ident,
            RegionRegistry.RegionSetId reg,
            Vector3 pos,
            Quaternion rot,
            Vector3 vel,
            bool hasEmotions,
            float hunger,
            float agitation,
            float fear)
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
                if (hasEmotions)
                {
                    pw.WriteBool(true);
                    pw.WriteSingle(hunger);
                    pw.WriteSingle(agitation);
                    pw.WriteSingle(fear);
                }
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

        private static void ApplyEmotionsToHostActor(ActorModel spawnedModel, GameObject go, float hunger, float agitation, float fear)
        {
            float clampedH = Mathf.Clamp01(hunger);
            float clampedA = Mathf.Clamp01(agitation);
            float clampedF = Mathf.Clamp01(fear);

            SlimeModel sm = spawnedModel as SlimeModel;
            if (sm != null)
            {
                if (sm.emotionHunger != null) sm.emotionHunger.currVal = clampedH;
                if (sm.emotionAgitation != null) sm.emotionAgitation.currVal = clampedA;
                if (sm.emotionFear != null) sm.emotionFear.currVal = clampedF;
            }
            else if (go != null)
            {
                SlimeEmotions se = go.GetComponent<SlimeEmotions>();
                if (se != null)
                {
                    IEnumerable<SlimeEmotions.EmotionState> states = se.GetAll();
                    if (states != null)
                    {
                        foreach (SlimeEmotions.EmotionState st in states)
                        {
                            if (st == null) continue;
                            if (st.emotion == SlimeEmotions.Emotion.HUNGER) st.currVal = clampedH;
                            else if (st.emotion == SlimeEmotions.Emotion.AGITATION) st.currVal = clampedA;
                            else if (st.emotion == SlimeEmotions.Emotion.FEAR) st.currVal = clampedF;
                        }
                    }
                }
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
            bool hasSlimeEmotions;
            byte hungerByte;
            byte agitationByte;
            byte fearByte;
            ActorModel spawnedModel = (SceneContext.Instance != null && SceneContext.Instance.GameModel != null)
                ? SafeGetActorModel(SceneContext.Instance.GameModel, actorId)
                : null;
            if (_pendingClientSpawnHasEmotions)
            {
                ApplyEmotionsToHostActor(spawnedModel, go, _pendingClientSpawnHunger, _pendingClientSpawnAgitation, _pendingClientSpawnFear);
            }
            GetHostActorResourceState(spawnedModel, go != null ? go.transform : null, out scale, out resState, out hasSlimeEmotions, out hungerByte, out agitationByte, out fearByte);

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
                if (hasSlimeEmotions)
                {
                    pw.WriteByte(hungerByte);
                    pw.WriteByte(agitationByte);
                    pw.WriteByte(fearByte);
                }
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
                long actorId = SafeGetActorId(actorObj);
                if (actorId <= 0) return;
                OwnerRecord rec;
                if (_actorOwners.TryGetValue(actorId, out rec))
                {
                    ReleaseHostOwnershipLocks(actorId, rec);
                    _actorOwners.Remove(actorId);
                }
                _hostActorsById.Remove(actorId);
                _hostFaceAnimators.Remove(actorId);
                _lastSentActorStates.Remove(actorId);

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
                    _remotePuppetsByHostId.Remove(hostActorId);
                    _remoteRegionMembersByHostId.Remove(hostActorId);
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
                        bool hasSlimeEmotions = false;
                        byte hByte = 0;
                        byte aByte = 0;
                        byte fByte = 0;
                        if (Identifiable.IsSlime(ident) && pr.HasBytes(3))
                        {
                            hasSlimeEmotions = true;
                            hByte = pr.ReadByte();
                            aByte = pr.ReadByte();
                            fByte = pr.ReadByte();
                        }
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            GameObject go = EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                            if (go != null)
                            {
                                PuppetActor puppet = go.GetComponent<PuppetActor>();
                                if (puppet != null)
                                {
                                    if (hasSlimeEmotions)
                                    {
                                        puppet.ApplyRemoteSlimeEmotions(DecodeEmotionByte(hByte), DecodeEmotionByte(aByte), DecodeEmotionByte(fByte));
                                    }
                                    puppet.ApplyRemoteResourceState(resState, scale);
                                }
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

                case PacketType.ActorSpawnQuery:
                    if (SessionAuthority.IsLocalAuthority && Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
                    {
                        HandleActorSpawnQueryOnHost(senderPeerId, pr);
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
                        bool hasEmotions = false;
                        float hunger = 0f;
                        float agitation = 0f;
                        float fear = 0f;
                        if (pr.HasBytes(1) && pr.ReadBool() && pr.HasBytes(12))
                        {
                            hasEmotions = true;
                            hunger = pr.ReadSingle();
                            agitation = pr.ReadSingle();
                            fear = pr.ReadSingle();
                        }
                        if (SessionAuthority.HasAuthorityOver(instId) && WorldSyncController.IsSyncableIdent(ident))
                        {
                            SpawnActorFromClientRequest(ident, reg, pos, rot, vel, hasEmotions, hunger, agitation, fear);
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
                        float nowClaim = Time.realtimeSinceStartup;
                        OwnerRecord rec;
                        if (_actorOwners.TryGetValue(actorId, out rec))
                        {
                            if (rec.PeerId != senderPeerId && (nowClaim - rec.LastHeartbeat) < 1.5f)
                            {
                                // Another peer actively owns this actor; don't steal ownership mid-hold
                                return true;
                            }
                        }
                        else
                        {
                            rec = new OwnerRecord();
                            _actorOwners[actorId] = rec;
                        }
                        _recentlyReleasedOwners.Remove(actorId);
                        rec.PeerId = senderPeerId;
                        rec.LastHeartbeat = nowClaim;
                        GameObject claimedGo = FindHostActorById(actorId);
                        DetachHostTreeJoint(claimedGo);
                        ApplyHostOwnershipLocks(claimedGo, rec);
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
            ClearClientActorsMap();

            _clearActorsScratch.Clear();
            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            Dictionary<long, ActorModel> allActors = gm != null ? gm.AllActors() : null;
            if (allActors != null && ActorModelTransformField != null)
            {
                foreach (ActorModel am in allActors.Values)
                {
                    if (am == null || !WorldSyncController.IsSyncableIdent(am.ident)) continue;
                    Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                    if (tr != null && tr.gameObject != null)
                    {
                        _clearActorsScratch.Add(tr.gameObject);
                    }
                }
            }
            else
            {
                Identifiable[] allIdents = UnityEngine.Object.FindObjectsOfType<Identifiable>();
                for (int i = 0; i < allIdents.Length; i++)
                {
                    Identifiable idComp = allIdents[i];
                    if (idComp == null || idComp.gameObject == null) continue;
                    if (!WorldSyncController.IsSyncableIdent(idComp.id)) continue;
                    _clearActorsScratch.Add(idComp.gameObject);
                }
            }

            WorldSyncController.BeginApplyingRemote();
            try
            {
                for (int i = 0; i < _clearActorsScratch.Count; i++)
                {
                    GameObject go = _clearActorsScratch[i];
                    if (go != null)
                    {
                        Destroyer.DestroyActor(go, "SRMP.ClientSnapshotClear", true);
                    }
                }
            }
            finally
            {
                _clearActorsScratch.Clear();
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
                ActorModel existingModel;
                if (all != null && all.TryGetValue(hostActorId, out existingModel))
                {
                    GameObject existingObj = null;
                    if (existingModel != null && ActorModelTransformField != null)
                    {
                        Transform tr = ActorModelTransformField.GetValue(existingModel) as Transform;
                        if (tr != null) existingObj = tr.gameObject;
                    }
                    if (existingObj != null && Identifiable.GetId(existingObj) == ident)
                    {
                        AttachPuppetComponent(hostActorId, existingObj, pos, rot);
                        return existingObj;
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
                    SyncClientNextActorId(hostActorId + 1);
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

        private void HandleActorSpawnQueryOnHost(int senderPeerId, PacketReader pr)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !WorldSyncController.IsInWorld()) return;
            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            if (gm == null) return;

            int count = pr.ReadByte();
            if (count > 64) count = 64;
            string instanceId = SessionIdentity.LocalInstanceId;

            for (int i = 0; i < count; i++)
            {
                if (!pr.HasBytes(1)) break;
                long actorId = (long)pr.ReadVarUInt64();
                if (actorId <= 0) continue;

                ActorModel am = SafeGetActorModel(gm, actorId);
                if (am == null || !WorldSyncController.IsSyncableIdent(am.ident)) continue;

                Transform tr = GetHostActorTransform(am);
                float scale;
                byte resState;
                bool hasSlimeEmotions;
                byte hungerByte;
                byte agitationByte;
                byte fearByte;
                GetHostActorResourceState(am, tr, out scale, out resState, out hasSlimeEmotions, out hungerByte, out agitationByte, out fearByte);
                RegionRegistry.RegionSetId reg = SanitizeRegionSet(am.currRegionSetId);

                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteString(instanceId);
                    pw.WriteInt64(am.actorId);
                    pw.WriteInt32((int)am.ident);
                    pw.WriteInt32((int)reg);
                    pw.WriteVector3(am.GetPos());
                    pw.WriteQuaternion(am.GetRot());
                    pw.WriteSingle(scale);
                    pw.WriteByte(resState);
                    if (hasSlimeEmotions)
                    {
                        pw.WriteByte(hungerByte);
                        pw.WriteByte(agitationByte);
                        pw.WriteByte(fearByte);
                    }
                    net.SendToPeer(senderPeerId, PacketType.ActorSpawned, pw.ToArray());
                }
            }
        }

        private GameObject ResolveExistingClientPuppet(long hostActorId, Vector3 pos, Quaternion rot)
        {
            if (hostActorId <= 0 || IsPendingDestroyOnClient(hostActorId)) return null;

            GameObject existing;
            if (_remoteActorsByHostId.TryGetValue(hostActorId, out existing) && existing != null)
            {
                return existing;
            }

            // O(1) lookup via GameModel in case the actor was loaded in save or instantiated before indexing
            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            if (gm != null && ActorModelTransformField != null)
            {
                ActorModel am = SafeGetActorModel(gm, hostActorId);
                if (am != null && WorldSyncController.IsSyncableIdent(am.ident))
                {
                    Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                    if (tr != null && tr.gameObject != null)
                    {
                        AttachPuppetComponent(hostActorId, tr.gameObject, pos, rot);
                        return tr.gameObject;
                    }
                }
            }
            return null;
        }

        private void ApplyRemoteActorBatch(PacketReader pr)
        {
            if (!WorldSyncController.IsInWorld()) return;
            if (WorldSyncController.Instance == null || !WorldSyncController.Instance.IsClientWorldReady) return;
            string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
            RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadSByte();
            Vector3 origin = pr.ReadVector3();
            int count = pr.ReadByte();
            bool sameInstance = instId == SessionIdentity.LocalInstanceId;

            float now = Time.realtimeSinceStartup;
            _missingSpawnQueryBatch.Clear();

            for (int i = 0; i < count; i++)
            {
                if (!pr.HasBytes(12)) break;
                long hostActorId = (long)pr.ReadVarUInt64();
                if (!pr.HasBytes(11)) break;
                byte flags = pr.ReadByte();
                Vector3 pos = pr.ReadQuantizedOffset(origin);
                Quaternion rot = pr.ReadCompressedQuaternion();
                float scale = 1f;
                if ((flags & BatchFlagHasScale) != 0)
                {
                    if (!pr.HasBytes(2)) break;
                    scale = pr.ReadUInt16() * 0.001f;
                }
                byte resState;
                if ((flags & BatchFlagHasResState) != 0)
                {
                    if (!pr.HasBytes(1)) break;
                    resState = pr.ReadByte();
                }
                else if ((flags & BatchFlagSlimeHappy) != 0)
                {
                    resState = SlimeDefaultHappyState;
                }
                else
                {
                    resState = 255;
                }
                bool hasSlimeEmotions = false;
                byte hByte = 0;
                byte aByte = 0;
                byte fByte = 0;
                if ((flags & BatchFlagHasSlimeEmotions) != 0)
                {
                    if (!pr.HasBytes(3)) break;
                    hasSlimeEmotions = true;
                    hByte = pr.ReadByte();
                    aByte = pr.ReadByte();
                    fByte = pr.ReadByte();
                }

                if (!sameInstance) continue;

                GameObject go = ResolveExistingClientPuppet(hostActorId, pos, rot);
                if (go != null)
                {
                    SyncClientPuppetRegionWake(hostActorId, go, reg, pos, rot);
                    PuppetActor puppet;
                    if (!_remotePuppetsByHostId.TryGetValue(hostActorId, out puppet) || puppet == null)
                    {
                        puppet = go.GetComponent<PuppetActor>();
                        if (puppet != null) _remotePuppetsByHostId[hostActorId] = puppet;
                    }
                    if (puppet != null)
                    {
                        if (!puppet.IsLocallyOwned)
                        {
                            puppet.SetTarget(pos, rot);
                        }
                        if (hasSlimeEmotions)
                        {
                            puppet.ApplyRemoteSlimeEmotions(DecodeEmotionByte(hByte), DecodeEmotionByte(aByte), DecodeEmotionByte(fByte));
                        }
                        puppet.ApplyRemoteResourceState(resState, scale);
                    }
                }
                else if (hostActorId > 0 && !IsPendingDestroyOnClient(hostActorId) && _missingSpawnQueryBatch.Count < 32)
                {
                    float nextAllowed;
                    if (!_missingSpawnQueryCooldowns.TryGetValue(hostActorId, out nextAllowed) || now >= nextAllowed)
                    {
                        _missingSpawnQueryCooldowns[hostActorId] = now + 1.5f;
                        _missingSpawnQueryBatch.Add(hostActorId);
                    }
                }
            }

            if (_missingSpawnQueryBatch.Count > 0 && NetworkManager.Instance != null)
            {
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteByte((byte)_missingSpawnQueryBatch.Count);
                    for (int i = 0; i < _missingSpawnQueryBatch.Count; i++)
                    {
                        pw.WriteVarUInt64((ulong)_missingSpawnQueryBatch[i]);
                    }
                    NetworkManager.Instance.SendReliable(PacketType.ActorSpawnQuery, pw.ToArray(), -1);
                }
                _missingSpawnQueryBatch.Clear();
            }

            if (_missingSpawnQueryCooldowns.Count > 128)
            {
                _cleanupIds.Clear();
                foreach (KeyValuePair<long, float> kv in _missingSpawnQueryCooldowns)
                {
                    if (now >= kv.Value) _cleanupIds.Add(kv.Key);
                }
                for (int i = 0; i < _cleanupIds.Count; i++)
                {
                    _missingSpawnQueryCooldowns.Remove(_cleanupIds[i]);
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
                    long cid = _cleanupIds[i];
                    _remoteActorsByHostId.Remove(cid);
                    _remotePuppetsByHostId.Remove(cid);
                    _remoteRegionMembersByHostId.Remove(cid);
                }
                if (_instanceIdToHostId.Count > _remoteActorsByHostId.Count + 64)
                {
                    _cleanupInstanceIds.Clear();
                    foreach (KeyValuePair<int, long> kv in _instanceIdToHostId)
                    {
                        if (!_remoteActorsByHostId.ContainsKey(kv.Value))
                        {
                            _cleanupInstanceIds.Add(kv.Key);
                        }
                    }
                    for (int i = 0; i < _cleanupInstanceIds.Count; i++)
                    {
                        _instanceIdToHostId.Remove(_cleanupInstanceIds[i]);
                    }
                    _cleanupInstanceIds.Clear();
                }
            }
        }

        private void DestroyRemoteActor(long hostActorId)
        {
            if (hostActorId <= 0) return;
            // Short tombstone so stale in-flight UDP ActorStateBatch packets cannot resurrect a freshly destroyed actor
            _pendingDestroyIds[hostActorId] = Time.realtimeSinceStartup + 4.0f;

            GameObject go;
            if (!_remoteActorsByHostId.TryGetValue(hostActorId, out go) || go == null)
            {
                bool worldReady = WorldSyncController.Instance != null && WorldSyncController.Instance.IsClientWorldReady;
                if (!worldReady)
                {
                    _deferredRemoteDestroys.Add(hostActorId);
                    return;
                }

                // Fallback O(1) lookup via GameModel in case the actor wasn't indexed yet
                GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
                if (gm != null && ActorModelTransformField != null)
                {
                    ActorModel am = SafeGetActorModel(gm, hostActorId);
                    if (am != null)
                    {
                        Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                        if (tr != null) go = tr.gameObject;
                    }
                }
            }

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

        private void SpawnActorFromClientRequest(
            Identifiable.Id ident,
            RegionRegistry.RegionSetId reg,
            Vector3 pos,
            Quaternion rot,
            Vector3 vel,
            bool hasEmotions,
            float hunger,
            float agitation,
            float fear)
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
                if (col.GetComponentInParent<RemotePlayerAvatar>() != null) continue;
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
            GameObject spawned = null;
            _pendingClientSpawnHasEmotions = hasEmotions;
            _pendingClientSpawnHunger = hunger;
            _pendingClientSpawnAgitation = agitation;
            _pendingClientSpawnFear = fear;
            try
            {
                spawned = SceneContext.Instance.GameModel.InstantiateActor(prefab, reg, pos, rot, false);
            }
            finally
            {
                _pendingClientSpawnHasEmotions = false;
            }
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

        private static void ApplyHostOwnershipLocks(GameObject go, OwnerRecord rec)
        {
            if (go == null || rec == null) return;
            Rigidbody rb = go.GetComponent<Rigidbody>();
            if (rb != null)
            {
                if (!rec.GravitySaved)
                {
                    rec.HadGravity = rb.useGravity;
                    rec.GravitySaved = true;
                }
                rb.useGravity = false;
            }
            if (!rec.BehaviorBlocked)
            {
                SlimeSubbehaviourPlexer plexer = go.GetComponent<SlimeSubbehaviourPlexer>();
                if (plexer != null)
                {
                    plexer.RegisterBehaviorBlocker();
                    rec.BlockedPlexer = plexer;
                    rec.BehaviorBlocked = true;
                }
            }
        }

        private void ReleaseHostOwnershipLocks(long hostActorId, OwnerRecord rec)
        {
            if (rec == null) return;
            if (rec.BehaviorBlocked)
            {
                if (rec.BlockedPlexer != null)
                {
                    rec.BlockedPlexer.UnregisterBehaviorBlocker();
                }
                rec.BlockedPlexer = null;
                rec.BehaviorBlocked = false;
            }
            if (rec.GravitySaved)
            {
                GameObject go = FindHostActorById(hostActorId);
                if (go != null)
                {
                    Rigidbody rb = go.GetComponent<Rigidbody>();
                    if (rb != null)
                    {
                        rb.useGravity = rec.HadGravity;
                    }
                }
                rec.GravitySaved = false;
            }
        }

        private void ApplyOwnedActorUpdateOnHost(int senderPeerId, long hostActorId, Vector3 pos, Quaternion rot)
        {
            float now = Time.realtimeSinceStartup;
            OwnerRecord rec;
            if (!_actorOwners.TryGetValue(hostActorId, out rec))
            {
                // Ignore late out-of-order unreliable UDP updates arriving right after a reliable release
                float releaseUntil;
                if (_recentlyReleasedOwners.TryGetValue(hostActorId, out releaseUntil))
                {
                    if (now < releaseUntil) return;
                    _recentlyReleasedOwners.Remove(hostActorId);
                }
                // Only accept position updates for actors with an active reliable claim
                return;
            }
            else if (rec.PeerId != senderPeerId)
            {
                return;
            }

            rec.LastHeartbeat = now;
            rec.TargetPos = pos;
            rec.TargetRot = rot;
            GameObject go = FindHostActorById(hostActorId);
            if (go != null)
            {
                DetachHostTreeJoint(go);
                ApplyHostOwnershipLocks(go, rec);
                if (!rec.HasTarget || (go.transform.position - pos).sqrMagnitude > 144f)
                {
                    go.transform.position = pos;
                    go.transform.rotation = rot;
                    rec.HasTarget = true;
                }
                Rigidbody rb = go.GetComponent<Rigidbody>();
                if (rb != null && !rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
        }

        private void TickHostOwnedActors(float dt)
        {
            if (_actorOwners.Count == 0 || dt <= 0.00001f) return;
            float t = 1f - Mathf.Exp(-22f * dt);
            foreach (KeyValuePair<long, OwnerRecord> kv in _actorOwners)
            {
                OwnerRecord rec = kv.Value;
                if (rec == null || !rec.HasTarget) continue;
                GameObject go = FindHostActorById(kv.Key);
                if (go == null) continue;
                go.transform.position = Vector3.Lerp(go.transform.position, rec.TargetPos, t);
                go.transform.rotation = Quaternion.Slerp(go.transform.rotation, rec.TargetRot, t);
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
            if (!_actorOwners.TryGetValue(hostActorId, out rec) || rec.PeerId != senderPeerId)
            {
                // Stale or non-owner release must not hijack or teleport an actor owned by Host or another peer
                return;
            }

            ReleaseHostOwnershipLocks(hostActorId, rec);
            _actorOwners.Remove(hostActorId);
            _recentlyReleasedOwners[hostActorId] = Time.realtimeSinceStartup + 0.5f;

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

            // O(1) direct lookup via GameModel (works even for hibernated/inactive actors)
            GameModel gm = SceneContext.Instance != null ? SceneContext.Instance.GameModel : null;
            if (gm != null && ActorModelTransformField != null)
            {
                ActorModel am = SafeGetActorModel(gm, hostActorId);
                if (am != null)
                {
                    Transform tr = ActorModelTransformField.GetValue(am) as Transform;
                    if (tr != null && tr.gameObject != null)
                    {
                        _hostActorsById[hostActorId] = tr.gameObject;
                        return tr.gameObject;
                    }
                }
            }

            RebuildHostActorCacheIfEmpty();
            if (_hostActorsById.TryGetValue(hostActorId, out go) && go != null)
            {
                return go;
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
                long actorId = _cleanupIds[i];
                OwnerRecord rec;
                if (_actorOwners.TryGetValue(actorId, out rec))
                {
                    ReleaseHostOwnershipLocks(actorId, rec);
                    _actorOwners.Remove(actorId);
                }
            }
        }

        private static RegionRegistry.RegionSetId SanitizeRegionSet(RegionRegistry.RegionSetId reg)
        {
            int raw = (int)reg;
            if (raw < 0 || raw > 6)
            {
                if (SceneContext.Instance != null && SceneContext.Instance.RegionRegistry != null)
                {
                    RegionRegistry.RegionSetId cur = SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId();
                    if ((int)cur >= 0) return cur;
                }
                return RegionRegistry.RegionSetId.HOME;
            }
            return reg;
        }
    }
}
