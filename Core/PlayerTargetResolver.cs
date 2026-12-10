using System;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Game;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Core
{
    /// <summary>
    /// Host-side resolver that generalizes Slime Rancher's single-player SceneContext.Instance.Player
    /// queries to consider all active connected players (Host + RemotePlayerAvatars) in the same
    /// instance and RegionSetId, with zero allocations and zero impact in single-player.
    /// </summary>
    public static class PlayerTargetResolver
    {
        public static bool HasRemotePlayersInActiveSession()
        {
            if (!SessionAuthority.IsLocalAuthority) return false;
            NetworkManager net = NetworkManager.Instance;
            return net != null && net.PlayerCount > 1;
        }

        public static bool IsRemotePlayerObject(GameObject go)
        {
            return go != null && go.GetComponent<RemotePlayerAvatar>() != null;
        }

        public static bool IsRemotePlayerCollider(Collider col)
        {
            if (col == null) return false;
            return col.GetComponent<RemotePlayerAvatar>() != null
                || col.GetComponentInParent<RemotePlayerAvatar>() != null;
        }

        private static RegionRegistry.RegionSetId NormalizeSetId(int rawSetId)
        {
            RegionRegistry.RegionSetId setId = (RegionRegistry.RegionSetId)rawSetId;
            if (setId == RegionRegistry.RegionSetId.UNSET) return RegionRegistry.RegionSetId.HOME;
            return setId;
        }

        private static bool MatchesSet(RegionRegistry.RegionSetId requiredSet, RegionRegistry.RegionSetId candidateSet)
        {
            if (requiredSet == RegionRegistry.RegionSetId.UNSET) return true;
            return candidateSet == requiredSet;
        }

        /// <summary>
        /// Returns the minimum squared distance from a world position to any active player
        /// (Host or remote) in the matching instance and RegionSetId.
        /// </summary>
        public static float GetMinSqrDistanceToAnyPlayer(Vector3 fromPos, RegionRegistry.RegionSetId requiredSet)
        {
            float bestSqr = float.MaxValue;

            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                RegionRegistry.RegionSetId hostSet = SceneContext.Instance.RegionRegistry != null
                    ? SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId()
                    : RegionRegistry.RegionSetId.HOME;
                if (MatchesSet(requiredSet, hostSet))
                {
                    bestSqr = (SceneContext.Instance.Player.transform.position - fromPos).sqrMagnitude;
                }
            }

            NetworkManager net = NetworkManager.Instance;
            if (net == null) return bestSqr;

            string localInst = SessionIdentity.NormalizeInstanceId(SessionIdentity.LocalInstanceId);
            foreach (RemotePlayerInfo rp in net.RemotePlayers)
            {
                if (rp == null) continue;
                string rpInst = SessionIdentity.NormalizeInstanceId(rp.InstanceId);
                if (!string.Equals(rpInst, localInst, StringComparison.Ordinal)) continue;
                if (!MatchesSet(requiredSet, NormalizeSetId(rp.RegionSetId))) continue;

                Vector3 rpPos = (rp.Avatar != null) ? rp.Avatar.transform.position : rp.Position;
                float sqr = (rpPos - fromPos).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                }
            }

            return bestSqr;
        }

        /// <summary>
        /// Returns the closest active player GameObject (Host or RemotePlayerAvatar) to fromPos
        /// within maxRangeSqr (pass float.MaxValue for unbounded).
        /// </summary>
        public static GameObject GetNearestPlayerObject(Vector3 fromPos, RegionRegistry.RegionSetId requiredSet, float maxRangeSqr)
        {
            GameObject best = null;
            float bestSqr = maxRangeSqr;

            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                RegionRegistry.RegionSetId hostSet = SceneContext.Instance.RegionRegistry != null
                    ? SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId()
                    : RegionRegistry.RegionSetId.HOME;
                if (MatchesSet(requiredSet, hostSet))
                {
                    float sqr = (SceneContext.Instance.Player.transform.position - fromPos).sqrMagnitude;
                    if (sqr <= bestSqr)
                    {
                        bestSqr = sqr;
                        best = SceneContext.Instance.Player;
                    }
                }
            }

            NetworkManager net = NetworkManager.Instance;
            if (net == null) return best;

            string localInst = SessionIdentity.NormalizeInstanceId(SessionIdentity.LocalInstanceId);
            foreach (RemotePlayerInfo rp in net.RemotePlayers)
            {
                if (rp == null || rp.Avatar == null || !rp.Avatar.gameObject.activeInHierarchy) continue;
                string rpInst = SessionIdentity.NormalizeInstanceId(rp.InstanceId);
                if (!string.Equals(rpInst, localInst, StringComparison.Ordinal)) continue;
                if (!MatchesSet(requiredSet, NormalizeSetId(rp.RegionSetId))) continue;

                float sqr = (rp.Avatar.transform.position - fromPos).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    best = rp.Avatar.gameObject;
                }
            }

            return best;
        }

        /// <summary>
        /// Returns the closest RemotePlayerAvatar GameObject (excluding Host) to fromPos
        /// within [minRangeSqr, maxRangeSqr], or null if none match.
        /// </summary>
        public static GameObject GetNearestRemotePlayerObject(Vector3 fromPos, RegionRegistry.RegionSetId requiredSet, float minRangeSqr, float maxRangeSqr, out float outSqrDist)
        {
            outSqrDist = float.MaxValue;
            GameObject best = null;
            float bestSqr = maxRangeSqr;

            NetworkManager net = NetworkManager.Instance;
            if (net == null) return null;

            string localInst = SessionIdentity.NormalizeInstanceId(SessionIdentity.LocalInstanceId);
            foreach (RemotePlayerInfo rp in net.RemotePlayers)
            {
                if (rp == null || rp.Avatar == null || !rp.Avatar.gameObject.activeInHierarchy) continue;
                string rpInst = SessionIdentity.NormalizeInstanceId(rp.InstanceId);
                if (!string.Equals(rpInst, localInst, StringComparison.Ordinal)) continue;
                if (!MatchesSet(requiredSet, NormalizeSetId(rp.RegionSetId))) continue;

                float sqr = (rp.Avatar.transform.position - fromPos).sqrMagnitude;
                if (sqr >= minRangeSqr && sqr < bestSqr)
                {
                    bestSqr = sqr;
                    best = rp.Avatar.gameObject;
                }
            }

            outSqrDist = bestSqr;
            return best;
        }
    }
}
