using System;
using System.Collections.Generic;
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
    /// </summary>
    public sealed class RemoteRegionModule
    {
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
        private readonly HashSet<int> _activePeersBuffer = new HashSet<int>();
        private readonly List<int> _removePeerIdsBuffer = new List<int>(8);
        private List<Region> _loadRegionsBuffer = new List<Region>(16);
        private List<Region> _keepRegionsBuffer = new List<Region>(16);

        private RegionRegistry.RegionSetId _lastLocalSet = RegionRegistry.RegionSetId.UNSET;
        private float _nextTickTime;

        public void Reset()
        {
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
                    tracked.RemoveAt(i);
                    continue;
                }
                if (_keepRegionsBuffer == null || !_keepRegionsBuffer.Contains(r))
                {
                    if (isHibernate) r.RemoveNonHibernateReference();
                    else r.RemoveNonProxiedReference();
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
                    if (isHibernate) r.AddNonHibernateReference();
                    else r.AddNonProxiedReference();
                    tracked.Add(r);
                }
            }
        }

        private static void ReleaseStateReferences(PeerRegionState state, RegionRegistry.RegionSetId expectedSet)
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
                    r.RemoveNonProxiedReference();
                }
            }
            state.NonProxied.Clear();
        }
    }
}
