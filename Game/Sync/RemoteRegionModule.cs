using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Core;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game.Sync
{
    /// <summary>
    /// Keeps Regions around every remote player un-hibernated and un-proxied on the Host
    /// so world simulation (CellDirector, spawners, crops, slimes, crates) runs wherever
    /// any player explores within the active RegionSetId, not only near the Host.
    /// For remote-only regions outside the Host's view, suppresses visual-only rendering
    /// (MeshRenderer/SkinnedMeshRenderer/Light/ParticleSystem) while keeping colliders,
    /// CellDirector, and RegionMembers active, and keeps the cheap distant proxyObj visible.
    /// </summary>
    public sealed class RemoteRegionModule
    {
        private static readonly FieldInfo RegionNonProxyRefCountField = AccessTools.Field(typeof(Region), "nonProxyRefCount");
        private static readonly FieldInfo RegionProxyObjField = AccessTools.Field(typeof(Region), "proxyObj");

        private sealed class SuppressedVisuals
        {
            public readonly List<Renderer> Renderers = new List<Renderer>(64);
            public readonly List<Light> Lights = new List<Light>(8);
            public readonly List<ParticleSystem> Particles = new List<ParticleSystem>(16);
            public readonly List<Terrain> Terrains = new List<Terrain>(4);
            public readonly List<bool> TerrainPrevHeightmap = new List<bool>(4);
            public readonly List<bool> TerrainPrevTrees = new List<bool>(4);
        }

        private sealed class PeerRegionState
        {
            public Vector3 LastPos;
            public RegionRegistry.RegionSetId LastSetId = RegionRegistry.RegionSetId.UNSET;
            public bool HasUpdatedOnce;
            public readonly List<Region> NonHibernated = new List<Region>(16);
            public readonly List<Region> NonProxied = new List<Region>(16);
        }

        private static readonly Vector3 DefaultWakeSize = new Vector3(160f, 160f, 160f);
        private static readonly Vector3 DefaultLoadSize = new Vector3(240f, 240f, 240f);
        private const float DefaultUnloadBuffer = 1.25f;
        private const float UpdateDistSqr = 25f; // 5m, matches RegionLoader.REGION_UPDATE_DIST

        private readonly Dictionary<int, PeerRegionState> _peerStates = new Dictionary<int, PeerRegionState>();
        private readonly Dictionary<Region, int> _remoteProxyRefCounts = new Dictionary<Region, int>();
        private readonly Dictionary<Region, SuppressedVisuals> _suppressedVisuals = new Dictionary<Region, SuppressedVisuals>();
        private readonly HashSet<int> _activePeersBuffer = new HashSet<int>();
        private readonly List<int> _removePeerIdsBuffer = new List<int>(8);
        private readonly List<Region> _restoreRegionsScratch = new List<Region>(32);
        private List<Region> _loadRegionsBuffer = new List<Region>(16);
        private List<Region> _keepRegionsBuffer = new List<Region>(16);

        private RegionRegistry.RegionSetId _lastLocalSet = RegionRegistry.RegionSetId.UNSET;
        private float _nextTickTime;

        public int SuppressedRegionCount { get { return _suppressedVisuals.Count; } }

        private static int GetRegionNonProxyRefCount(Region r)
        {
            if (r == null || RegionNonProxyRefCountField == null) return 0;
            try
            {
                object val = RegionNonProxyRefCountField.GetValue(r);
                if (val is int) return (int)val;
            }
            catch { }
            return 0;
        }

        private static GameObject GetRegionProxyObj(Region r)
        {
            if (r == null || RegionProxyObjField == null) return null;
            try
            {
                return RegionProxyObjField.GetValue(r) as GameObject;
            }
            catch { return null; }
        }

        private bool IsRemoteOnlyUnproxied(Region r)
        {
            if (r == null || !SessionAuthority.IsLocalAuthority) return false;
            int remoteCount;
            if (!_remoteProxyRefCounts.TryGetValue(r, out remoteCount) || remoteCount <= 0) return false;
            int totalCount = GetRegionNonProxyRefCount(r);
            return totalCount > 0 && totalCount <= remoteCount;
        }

        private void IncrementRemoteProxyRef(Region r)
        {
            if (r == null) return;
            int count;
            _remoteProxyRefCounts.TryGetValue(r, out count);
            _remoteProxyRefCounts[r] = count + 1;
        }

        private int DecrementRemoteProxyRef(Region r)
        {
            if (r == null) return 0;
            int count;
            if (!_remoteProxyRefCounts.TryGetValue(r, out count)) return 0;
            count--;
            if (count <= 0)
            {
                _remoteProxyRefCounts.Remove(r);
                return 0;
            }
            _remoteProxyRefCounts[r] = count;
            return count;
        }

        public void OnRegionUnproxied(Region r)
        {
            if (r == null || !SessionAuthority.IsLocalAuthority) return;
            if (IsRemoteOnlyUnproxied(r))
            {
                SuppressRegionVisuals(r);
            }
            else if (_suppressedVisuals.ContainsKey(r))
            {
                RestoreRegionVisuals(r, true);
            }
        }

        public void OnRegionProxyRefChanged(Region r)
        {
            if (r == null || !SessionAuthority.IsLocalAuthority) return;
            int totalCount = GetRegionNonProxyRefCount(r);
            if (totalCount <= 0)
            {
                if (_suppressedVisuals.ContainsKey(r))
                {
                    RestoreRegionVisuals(r, false);
                }
                return;
            }

            if (IsRemoteOnlyUnproxied(r))
            {
                if (!_suppressedVisuals.ContainsKey(r))
                {
                    SuppressRegionVisuals(r);
                }
            }
            else if (_suppressedVisuals.ContainsKey(r))
            {
                RestoreRegionVisuals(r, true);
            }
        }

        public void OnRegionSetDeactivated(Region r)
        {
            if (r == null) return;
            _remoteProxyRefCounts.Remove(r);
            if (_suppressedVisuals.ContainsKey(r))
            {
                RestoreRegionVisuals(r, false);
            }
        }

        private void SuppressRegionVisuals(Region r)
        {
            if (r == null || r.root == null || _suppressedVisuals.ContainsKey(r)) return;

            SuppressedVisuals sv = new SuppressedVisuals();

            Renderer[] renderers = r.root.GetComponentsInChildren<Renderer>(false);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer rend = renderers[i];
                if (rend == null || !rend.enabled) continue;
                if (rend.GetComponentInParent<Identifiable>() != null) continue;
                if (rend.GetComponentInParent<RemotePlayerAvatar>() != null) continue;
                rend.enabled = false;
                sv.Renderers.Add(rend);
            }

            Light[] lights = r.root.GetComponentsInChildren<Light>(false);
            for (int i = 0; i < lights.Length; i++)
            {
                Light lt = lights[i];
                if (lt == null || !lt.enabled) continue;
                lt.enabled = false;
                sv.Lights.Add(lt);
            }

            ParticleSystem[] particles = r.root.GetComponentsInChildren<ParticleSystem>(false);
            for (int i = 0; i < particles.Length; i++)
            {
                ParticleSystem ps = particles[i];
                if (ps == null) continue;
                ParticleSystem.EmissionModule em = ps.emission;
                if (em.enabled)
                {
                    em.enabled = false;
                    ps.Pause(false);
                    sv.Particles.Add(ps);
                }
            }

            Terrain[] terrains = r.root.GetComponentsInChildren<Terrain>(false);
            for (int i = 0; i < terrains.Length; i++)
            {
                Terrain ter = terrains[i];
                if (ter == null) continue;
                if (ter.drawHeightmap || ter.drawTreesAndFoliage)
                {
                    sv.Terrains.Add(ter);
                    sv.TerrainPrevHeightmap.Add(ter.drawHeightmap);
                    sv.TerrainPrevTrees.Add(ter.drawTreesAndFoliage);
                    ter.drawHeightmap = false;
                    ter.drawTreesAndFoliage = false;
                }
            }

            _suppressedVisuals[r] = sv;

            // Keep distant low-poly proxy mesh visible to Host so there is no visual hole on the horizon
            GameObject proxyObj = GetRegionProxyObj(r);
            if (proxyObj != null && !proxyObj.activeSelf)
            {
                proxyObj.SetActive(true);
            }
        }

        private void RestoreRegionVisuals(Region r, bool hideProxyObj)
        {
            SuppressedVisuals sv;
            if (r == null || !_suppressedVisuals.TryGetValue(r, out sv)) return;
            _suppressedVisuals.Remove(r);

            for (int i = 0; i < sv.Renderers.Count; i++)
            {
                Renderer rend = sv.Renderers[i];
                if (rend != null && rend.gameObject != null && rend.gameObject.activeSelf) rend.enabled = true;
            }
            for (int i = 0; i < sv.Lights.Count; i++)
            {
                Light lt = sv.Lights[i];
                if (lt != null && lt.gameObject != null && lt.gameObject.activeSelf) lt.enabled = true;
            }
            for (int i = 0; i < sv.Particles.Count; i++)
            {
                ParticleSystem ps = sv.Particles[i];
                if (ps != null)
                {
                    ParticleSystem.EmissionModule em = ps.emission;
                    em.enabled = true;
                    if (ps.gameObject.activeInHierarchy) ps.Play(false);
                }
            }
            for (int i = 0; i < sv.Terrains.Count; i++)
            {
                Terrain ter = sv.Terrains[i];
                if (ter != null)
                {
                    ter.drawHeightmap = sv.TerrainPrevHeightmap[i];
                    ter.drawTreesAndFoliage = sv.TerrainPrevTrees[i];
                }
            }

            if (hideProxyObj && !r.Proxied)
            {
                GameObject proxyObj = GetRegionProxyObj(r);
                if (proxyObj != null && proxyObj.activeSelf)
                {
                    proxyObj.SetActive(false);
                }
            }
        }

        private void RestoreAllSuppressedVisuals()
        {
            if (_suppressedVisuals.Count == 0) return;
            _restoreRegionsScratch.Clear();
            foreach (Region r in _suppressedVisuals.Keys)
            {
                _restoreRegionsScratch.Add(r);
            }
            for (int i = 0; i < _restoreRegionsScratch.Count; i++)
            {
                RestoreRegionVisuals(_restoreRegionsScratch[i], true);
            }
            _restoreRegionsScratch.Clear();
            _suppressedVisuals.Clear();
        }

        public void Reset()
        {
            RestoreAllSuppressedVisuals();
            _remoteProxyRefCounts.Clear();

            bool canRelease = WorldSyncController.IsInWorld()
                && SceneContext.Instance != null
                && SceneContext.Instance.RegionRegistry != null;
            RegionRegistry.RegionSetId curSet = canRelease
                ? SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId()
                : RegionRegistry.RegionSetId.UNSET;

            foreach (KeyValuePair<int, PeerRegionState> kv in _peerStates)
            {
                if (canRelease)
                {
                    ReleaseStateReferences(kv.Value, curSet);
                }
                else
                {
                    kv.Value.NonHibernated.Clear();
                    kv.Value.NonProxied.Clear();
                }
            }
            _peerStates.Clear();
            _activePeersBuffer.Clear();
            _removePeerIdsBuffer.Clear();
            _loadRegionsBuffer.Clear();
            _keepRegionsBuffer.Clear();
            _lastLocalSet = RegionRegistry.RegionSetId.UNSET;
            _nextTickTime = 0f;
        }

        public void ReleasePeer(int peerId)
        {
            PeerRegionState state;
            if (!_peerStates.TryGetValue(peerId, out state)) return;

            bool canRelease = WorldSyncController.IsInWorld()
                && SceneContext.Instance != null
                && SceneContext.Instance.RegionRegistry != null;
            if (canRelease)
            {
                RegionRegistry.RegionSetId curSet = SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId();
                ReleaseStateReferences(state, curSet);
            }
            _peerStates.Remove(peerId);
        }

        public void Tick(NetworkManager net, float now)
        {
            if (!SessionAuthority.IsLocalAuthority)
            {
                if (_peerStates.Count > 0) Reset();
                return;
            }

            if (now < _nextTickTime) return;
            _nextTickTime = now + 0.25f;

            if (SceneContext.Instance == null || SceneContext.Instance.RegionRegistry == null) return;
            RegionRegistry reg = SceneContext.Instance.RegionRegistry;
            RegionRegistry.RegionSetId localSet = reg.GetCurrentRegionSetId();

            // When local RegionSetId changes, RegionLoader.LoadRegion calls OnRegionSetDeactivated()
            // on the previous set, resetting all refCounts to 0. Clear tracked lists without decrementing.
            if (localSet != _lastLocalSet)
            {
                RestoreAllSuppressedVisuals();
                _remoteProxyRefCounts.Clear();
                foreach (KeyValuePair<int, PeerRegionState> kv in _peerStates)
                {
                    kv.Value.NonHibernated.Clear();
                    kv.Value.NonProxied.Clear();
                    kv.Value.HasUpdatedOnce = false;
                    kv.Value.LastSetId = RegionRegistry.RegionSetId.UNSET;
                }
                _lastLocalSet = localSet;
            }

            Vector3 wakeSize;
            Vector3 loadSize;
            float unloadBuffer;
            ReadRegionLoaderSizes(out wakeSize, out loadSize, out unloadBuffer);

            _activePeersBuffer.Clear();
            string localInst = SessionIdentity.LocalInstanceId;

            foreach (RemotePlayerInfo rp in net.RemotePlayers)
            {
                if (rp == null) continue;
                _activePeersBuffer.Add(rp.PlayerId);

                PeerRegionState state;
                if (!_peerStates.TryGetValue(rp.PlayerId, out state))
                {
                    state = new PeerRegionState();
                    _peerStates[rp.PlayerId] = state;
                }

                string rpInst = SessionIdentity.NormalizeInstanceId(rp.InstanceId);
                RegionRegistry.RegionSetId rpSet = (RegionRegistry.RegionSetId)rp.RegionSetId;
                if (!Enum.IsDefined(typeof(RegionRegistry.RegionSetId), rpSet) || rpSet == RegionRegistry.RegionSetId.UNSET)
                {
                    rpSet = RegionRegistry.RegionSetId.HOME;
                }

                if (rpInst != localInst || rpSet != localSet)
                {
                    if (state.NonHibernated.Count > 0 || state.NonProxied.Count > 0)
                    {
                        ReleaseStateReferences(state, localSet);
                    }
                    state.HasUpdatedOnce = false;
                    state.LastSetId = rpSet;
                    continue;
                }

                if (state.HasUpdatedOnce
                    && state.LastSetId == localSet
                    && (rp.Position - state.LastPos).sqrMagnitude < UpdateDistSqr)
                {
                    continue;
                }

                state.HasUpdatedOnce = true;
                state.LastPos = rp.Position;
                state.LastSetId = localSet;

                UpdateRegionList(reg, localSet, rp.Position, wakeSize, wakeSize * unloadBuffer, state.NonHibernated, true);
                UpdateRegionList(reg, localSet, rp.Position, loadSize, loadSize * unloadBuffer, state.NonProxied, false);
            }

            if (_peerStates.Count > _activePeersBuffer.Count)
            {
                _removePeerIdsBuffer.Clear();
                foreach (KeyValuePair<int, PeerRegionState> kv in _peerStates)
                {
                    if (!_activePeersBuffer.Contains(kv.Key))
                    {
                        _removePeerIdsBuffer.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _removePeerIdsBuffer.Count; i++)
                {
                    ReleasePeer(_removePeerIdsBuffer[i]);
                }
            }
        }

        private static void ReadRegionLoaderSizes(out Vector3 wakeSize, out Vector3 loadSize, out float unloadBuffer)
        {
            wakeSize = DefaultWakeSize;
            loadSize = DefaultLoadSize;
            unloadBuffer = DefaultUnloadBuffer;

            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                RegionLoader rl = SceneContext.Instance.Player.GetComponent<RegionLoader>();
                if (rl != null)
                {
                    if (rl.WakeSize.sqrMagnitude > 1f) wakeSize = rl.WakeSize;
                    if (rl.LoadSize.sqrMagnitude > 1f) loadSize = rl.LoadSize;
                    if (rl.UnloadBuffer >= 1f) unloadBuffer = rl.UnloadBuffer;
                }
            }
        }

        private void UpdateRegionList(
            RegionRegistry reg,
            RegionRegistry.RegionSetId setId,
            Vector3 pos,
            Vector3 loadSize,
            Vector3 keepSize,
            List<Region> tracked,
            bool isHibernate)
        {
            if (_loadRegionsBuffer == null) _loadRegionsBuffer = new List<Region>(16);
            if (_keepRegionsBuffer == null) _keepRegionsBuffer = new List<Region>(16);
            _loadRegionsBuffer.Clear();
            _keepRegionsBuffer.Clear();

            reg.GetContaining(setId, ref _loadRegionsBuffer, new Bounds(pos, loadSize));
            reg.GetContaining(setId, ref _keepRegionsBuffer, new Bounds(pos, keepSize));

            for (int i = tracked.Count - 1; i >= 0; i--)
            {
                Region r = tracked[i];
                if (r == null || r.setId != setId)
                {
                    if (r != null && !isHibernate)
                    {
                        if (DecrementRemoteProxyRef(r) <= 0)
                        {
                            RestoreRegionVisuals(r, true);
                        }
                    }
                    tracked.RemoveAt(i);
                    continue;
                }
                if (_keepRegionsBuffer == null || !_keepRegionsBuffer.Contains(r))
                {
                    if (isHibernate)
                    {
                        r.RemoveNonHibernateReference();
                    }
                    else
                    {
                        if (DecrementRemoteProxyRef(r) <= 0)
                        {
                            RestoreRegionVisuals(r, true);
                        }
                        r.RemoveNonProxiedReference();
                    }
                    tracked.RemoveAt(i);
                }
            }

            if (_loadRegionsBuffer == null) return;
            for (int i = 0; i < _loadRegionsBuffer.Count; i++)
            {
                Region r = _loadRegionsBuffer[i];
                if (r == null || r.setId != setId) continue;
                if (!tracked.Contains(r))
                {
                    if (isHibernate)
                    {
                        r.AddNonHibernateReference();
                    }
                    else
                    {
                        IncrementRemoteProxyRef(r);
                        r.AddNonProxiedReference();
                    }
                    tracked.Add(r);
                }
            }
        }

        private void ReleaseStateReferences(PeerRegionState state, RegionRegistry.RegionSetId expectedSet)
        {
            for (int i = state.NonHibernated.Count - 1; i >= 0; i--)
            {
                Region r = state.NonHibernated[i];
                if (r != null && r.setId == expectedSet)
                {
                    r.RemoveNonHibernateReference();
                }
            }
            state.NonHibernated.Clear();

            for (int i = state.NonProxied.Count - 1; i >= 0; i--)
            {
                Region r = state.NonProxied[i];
                if (r != null && r.setId == expectedSet)
                {
                    if (DecrementRemoteProxyRef(r) <= 0)
                    {
                        RestoreRegionVisuals(r, true);
                    }
                    r.RemoveNonProxiedReference();
                }
            }
            state.NonProxied.Clear();
        }
    }
}
