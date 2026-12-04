using System;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using SlimeRancherMP.Core;
using UnityEngine;

namespace SlimeRancherMP.Game
{
    /// <summary>
    /// Controls a client-side synced actor (slime, plort, food, crate) in puppet mode.
    /// Disables local gravity/drift when controlled by the authority, and sends
    /// authoritative position updates while the local client holds Vacpack ownership.
    /// </summary>
    public sealed class PuppetActor : MonoBehaviour
    {
        private static readonly MethodInfo ResourceCycleDetachMethod = AccessTools.Method(typeof(ResourceCycle), "DetachFromJoint");
        private static readonly FieldInfo ResourceCycleModelField = AccessTools.Field(typeof(ResourceCycle), "model");
        private static readonly MethodInfo ResourceCycleSetRottenMethod = AccessTools.Method(typeof(ResourceCycle), "SetRotten", new Type[] { typeof(bool) });

        public static void DetachResourceFromJoint(ResourceCycle rc)
        {
            if (rc != null && ResourceCycleDetachMethod != null)
            {
                ResourceCycleDetachMethod.Invoke(rc, null);
            }
        }

        public static ResourceCycle.State GetResourceState(ResourceCycle rc)
        {
            if (rc != null && ResourceCycleModelField != null)
            {
                ProduceModel pm = ResourceCycleModelField.GetValue(rc) as ProduceModel;
                if (pm != null)
                {
                    return pm.state;
                }
            }
            return ResourceCycle.State.EDIBLE;
        }

        public static void SetResourceRotten(ResourceCycle rc, bool immediate)
        {
            if (rc != null && ResourceCycleSetRottenMethod != null)
            {
                ResourceCycleSetRottenMethod.Invoke(rc, new object[] { immediate });
            }
        }

        public long HostActorId { get; set; }
        public bool IsLocallyOwned { get; set; }

        private Vector3 _targetPos;
        private Quaternion _targetRot;
        private Vector3 _baseScale = Vector3.one;
        private bool _hasSnapshot;
        private float _nextOwnerSendTime;
        private float _lastOwnedTime = -100f;

        private Rigidbody _rb;
        private RigidbodyConstraints _defaultConstraints = RigidbodyConstraints.None;
        private bool _defaultUseGravity = true;
        private Vacuumable _vac;
        private ResourceCycle _rc;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            if (_rb != null)
            {
                _defaultConstraints = _rb.constraints;
                _defaultUseGravity = _rb.useGravity;
            }
            _vac = GetComponent<Vacuumable>();
            _rc = GetComponent<ResourceCycle>();
            _baseScale = transform.localScale;
            if (_baseScale.x <= 0.001f) _baseScale = Vector3.one;
        }

        public void SetTarget(Vector3 pos, Quaternion rot)
        {
            _targetPos = pos;
            _targetRot = rot;
            if (!_hasSnapshot)
            {
                transform.position = pos;
                transform.rotation = rot;
                _hasSnapshot = true;
            }
        }

        public static bool IsLocalPlayerVacJoint(Joint joint)
        {
            if (joint == null || SceneContext.Instance == null || SceneContext.Instance.Player == null) return false;
            return joint.transform.IsChildOf(SceneContext.Instance.Player.transform);
        }

        public bool WasRecentlyLocallyOwned(float windowSeconds)
        {
            return IsLocallyOwned || (Time.realtimeSinceStartup - _lastOwnedTime) <= windowSeconds;
        }

        public void SetLocalOwnership(bool owned)
        {
            if (owned || IsLocallyOwned)
            {
                _lastOwnedTime = Time.realtimeSinceStartup;
            }
            IsLocallyOwned = owned;
            if (_rb != null)
            {
                _rb.useGravity = owned ? _defaultUseGravity : false;
                _rb.constraints = owned ? _defaultConstraints : RigidbodyConstraints.FreezeAll;
            }
        }

        public void ApplyRemoteResourceState(byte resState, float scale)
        {
            if (resState == 255) return;

            if (_rc == null) _rc = GetComponent<ResourceCycle>();
            if (_vac == null) _vac = GetComponent<Vacuumable>();
            if (_rb == null) _rb = GetComponent<Rigidbody>();

            // Detach any client-side tree branch joint so the puppet tracks Host state cleanly
            if (_rc != null && !IsLocallyOwned)
            {
                WorldSyncController.BeginApplyingRemote();
                try
                {
                    DetachResourceFromJoint(_rc);
                }
                finally
                {
                    WorldSyncController.EndApplyingRemote();
                }
            }

            if (_vac != null && _vac.isCaptive() && !IsLocalPlayerVacJoint(_vac.CaptiveToJoint()))
            {
                _vac.release();
            }

            if (!IsLocallyOwned)
            {
                if (scale > 0.01f)
                {
                    float baseX = _baseScale.x > 0.001f ? _baseScale.x : 1f;
                    transform.localScale = _baseScale * (scale / baseX);
                }

                bool isRipeOrEdible = resState != (byte)ResourceCycle.State.UNRIPE;
                if (_rb != null && isRipeOrEdible && _rb.isKinematic)
                {
                    _rb.isKinematic = false;
                }

                if (_rc != null && _vac != null && _rc.vacuumableWhenRipe)
                {
                    if (_vac.enabled != isRipeOrEdible)
                    {
                        _vac.enabled = isRipeOrEdible;
                    }
                }

                if (_rc != null && resState == (byte)ResourceCycle.State.ROTTEN && GetResourceState(_rc) != ResourceCycle.State.ROTTEN)
                {
                    WorldSyncController.BeginApplyingRemote();
                    try
                    {
                        SetResourceRotten(_rc, true);
                    }
                    finally
                    {
                        WorldSyncController.EndApplyingRemote();
                    }
                }
            }
        }

        private void Update()
        {
            if (!SessionAuthority.IsClientMode)
            {
                if (_rb != null)
                {
                    if (_rb.useGravity != _defaultUseGravity) _rb.useGravity = _defaultUseGravity;
                    if (_rb.constraints != _defaultConstraints) _rb.constraints = _defaultConstraints;
                }
                return;
            }

            if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null && GameContext.Instance.AutoSaveDirector.IsLoadingGame())
            {
                return;
            }

            // Only treat captive joints belonging to the local player's Vacpack as local ownership;
            // tree branch joints on fruits must NOT trigger ownership claims.
            bool isCaptiveToLocalVac = _vac != null && _vac.isCaptive() && IsLocalPlayerVacJoint(_vac.CaptiveToJoint());
            bool heldOrCaptive = _vac != null && (_vac.isHeld() || isCaptiveToLocalVac);

            if (heldOrCaptive && !IsLocallyOwned && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.ClaimActorOwnership(HostActorId);
                SetLocalOwnership(true);
            }
            else if (!heldOrCaptive && IsLocallyOwned)
            {
                if (WorldSyncController.Instance != null)
                {
                    Vector3 vel = _rb != null ? _rb.velocity : Vector3.zero;
                    Vector3 safePos = WorldSyncController.ClampSafeSpawnPosition(transform.position, ref vel);
                    transform.position = safePos;
                    WorldSyncController.Instance.ReleaseActorOwnership(HostActorId, safePos, transform.rotation, vel);
                }
                SetLocalOwnership(false);
                _targetPos = transform.position;
                _targetRot = transform.rotation;
            }

            if (IsLocallyOwned)
            {
                _lastOwnedTime = Time.realtimeSinceStartup;
                float now = Time.realtimeSinceStartup;
                if (now >= _nextOwnerSendTime && WorldSyncController.Instance != null)
                {
                    _nextOwnerSendTime = now + 0.05f; // 20 Hz while vacuuming
                    WorldSyncController.Instance.SendOwnedActorUpdate(HostActorId, transform.position, transform.rotation);
                }
                return;
            }

            if (!_hasSnapshot) return;

            if (_rb != null && !_rb.isKinematic)
            {
                _rb.useGravity = false;
                if (_rb.constraints != RigidbodyConstraints.FreezeAll)
                {
                    _rb.constraints = RigidbodyConstraints.FreezeAll;
                }
                _rb.velocity = Vector3.zero;
                _rb.angularVelocity = Vector3.zero;
            }

            float dt = Time.deltaTime;
            float t = Mathf.Clamp01(dt * 18f);

            if ((transform.position - _targetPos).sqrMagnitude > 144f)
            {
                transform.position = _targetPos;
            }
            else
            {
                transform.position = Vector3.Lerp(transform.position, _targetPos, t);
            }

            transform.rotation = Quaternion.Slerp(transform.rotation, _targetRot, t);
        }
    }
}
