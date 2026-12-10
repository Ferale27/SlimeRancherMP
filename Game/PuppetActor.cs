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
        private static readonly FieldInfo IdentifiableModelField = AccessTools.Field(typeof(Identifiable), "model");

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
        public bool IsRegisteredInSyncLoop { get; set; }

        private Vector3 _targetPos;
        private Quaternion _targetRot;
        private Vector3 _estVel;
        private float _lastTargetTime;
        private Vector3 _baseScale = Vector3.one;
        private bool _hasSnapshot;
        private float _nextOwnerSendTime;
        private float _lastOwnedTime = -100f;

        private Rigidbody _rb;
        private RigidbodyConstraints _defaultConstraints = RigidbodyConstraints.None;
        private bool _defaultUseGravity = true;
        private Vacuumable _vac;
        private ResourceCycle _rc;
        private SlimeAppearanceApplicator _appearanceApp;
        private SlimeFeral _slimeFeral;
        private Identifiable _identifiable;
        private SlimeModel _slimeModel;
        private byte _lastAppliedSlimeState = 255;
        private byte _desiredSlimeState = 255;
        private bool _detachedResourceJoint;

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
            _appearanceApp = GetComponent<SlimeAppearanceApplicator>();
            _slimeFeral = GetComponent<SlimeFeral>();
            _identifiable = GetComponent<Identifiable>();
            _baseScale = transform.localScale;
            if (_baseScale.x <= 0.001f) _baseScale = Vector3.one;
        }

        public void SetTarget(Vector3 pos, Quaternion rot)
        {
            float now = Time.realtimeSinceStartup;
            if (_hasSnapshot)
            {
                float dtSnap = now - _lastTargetTime;
                Vector3 delta = pos - _targetPos;
                if (dtSnap >= 0.015f && dtSnap <= 0.25f && delta.sqrMagnitude < 64f)
                {
                    _estVel = Vector3.ClampMagnitude(delta / dtSnap, 25f);
                }
                else
                {
                    _estVel = Vector3.zero;
                }
            }
            _lastTargetTime = now;
            _targetPos = pos;
            _targetRot = rot;
            if (!_hasSnapshot || !gameObject.activeInHierarchy || !enabled)
            {
                transform.position = pos;
                transform.rotation = rot;
                _estVel = Vector3.zero;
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

        public void RestorePhysicsDefaults()
        {
            if (_rb != null)
            {
                _rb.useGravity = _defaultUseGravity;
                _rb.constraints = _defaultConstraints;
            }
            IsLocallyOwned = false;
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
            if (!gameObject.activeInHierarchy || !enabled) return;

            if (!IsLocallyOwned && scale > 0.01f)
            {
                float baseX = _baseScale.x > 0.001f ? _baseScale.x : 1f;
                Vector3 desiredScale = _baseScale * (scale / baseX);
                if ((transform.localScale - desiredScale).sqrMagnitude > 0.000025f)
                {
                    transform.localScale = desiredScale;
                }
            }

            if (resState == 255) return;

            // Bit 7 (0x80) indicates packed Slime visual/emotion state (SlimeExpression + Feral + Glitch)
            if ((resState & 0x80) != 0)
            {
                ApplyRemoteSlimeVisualState(resState);
                return;
            }

            if (_rc == null) _rc = GetComponent<ResourceCycle>();
            if (_vac == null) _vac = GetComponent<Vacuumable>();
            if (_rb == null) _rb = GetComponent<Rigidbody>();

            // Detach any client-side tree branch joint once (or if re-attached) instead of invoking reflection at 15 Hz
            if (_rc != null && !IsLocallyOwned && (!_detachedResourceJoint || (_vac != null && _vac.isCaptive())))
            {
                WorldSyncController.BeginApplyingRemote();
                try
                {
                    DetachResourceFromJoint(_rc);
                    _detachedResourceJoint = true;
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

        private SlimeModel GetSlimeModel()
        {
            if (_slimeModel != null) return _slimeModel;
            if (_identifiable == null) _identifiable = GetComponent<Identifiable>();
            if (_identifiable != null && IdentifiableModelField != null)
            {
                _slimeModel = IdentifiableModelField.GetValue(_identifiable) as SlimeModel;
            }
            if (_slimeModel == null && SceneContext.Instance != null && SceneContext.Instance.GameModel != null)
            {
                _slimeModel = Sync.ActorSyncModule.SafeGetActorModel(SceneContext.Instance.GameModel, HostActorId) as SlimeModel;
            }
            return _slimeModel;
        }

        public void ApplyRemoteSlimeEmotions(float hunger, float agitation, float fear)
        {
            if (!enabled) return;
            SlimeModel sm = GetSlimeModel();
            if (sm == null) return;
            if (sm.emotionHunger != null) sm.emotionHunger.currVal = Mathf.Clamp01(hunger);
            if (sm.emotionAgitation != null) sm.emotionAgitation.currVal = Mathf.Clamp01(agitation);
            if (sm.emotionFear != null) sm.emotionFear.currVal = Mathf.Clamp01(fear);
        }

        public void ReapplySlimeVisualState()
        {
            if (_desiredSlimeState == 255) return;
            byte desired = _desiredSlimeState;
            _lastAppliedSlimeState = 255;
            ApplyRemoteSlimeVisualState(desired);
        }

        private void ApplyRemoteSlimeVisualState(byte packed)
        {
            _desiredSlimeState = packed;
            if (packed == _lastAppliedSlimeState) return;
            _lastAppliedSlimeState = packed;

            SlimeFace.SlimeExpression expr = (SlimeFace.SlimeExpression)(packed & 0x1F);
            bool isFeral = (packed & 0x20) != 0;
            bool isGlitch = (packed & 0x40) != 0;

            SlimeModel sm = GetSlimeModel();
            if (sm != null && sm.isGlitch != isGlitch)
            {
                sm.isGlitch = isGlitch;
            }

            if (_slimeFeral == null) _slimeFeral = GetComponent<SlimeFeral>();
            if (_slimeFeral != null)
            {
                bool curFeral = _slimeFeral.IsFeral();
                if (isFeral != curFeral)
                {
                    WorldSyncController.BeginApplyingRemote();
                    try
                    {
                        if (isFeral) _slimeFeral.SetFeral();
                        else _slimeFeral.ClearFeral(true);
                    }
                    catch { }
                    finally
                    {
                        WorldSyncController.EndApplyingRemote();
                    }
                }
            }

            if (_appearanceApp == null) _appearanceApp = GetComponent<SlimeAppearanceApplicator>();
            if (_appearanceApp != null && _appearanceApp.Appearance != null && _appearanceApp.Appearance.Face != null)
            {
                try
                {
                    _appearanceApp.SetExpression(expr);
                }
                catch { }
            }
            else
            {
                // Appearance not initialized yet; retry on next batch
                _lastAppliedSlimeState = 255;
            }
        }

        /// <summary>
        /// Event-driven ownership transition invoked immediately from Vacuumable capture/release/SetHeld hooks
        /// (and as a safety check for owned/captive puppets during centralized ticking).
        /// </summary>
        public void OnVacuumStateChanged()
        {
            if (!SessionAuthority.IsClientMode) return;
            if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null && GameContext.Instance.AutoSaveDirector.IsLoadingGame())
            {
                return;
            }
            if (_vac == null) _vac = GetComponent<Vacuumable>();
            if (_rb == null) _rb = GetComponent<Rigidbody>();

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
                if (WorldSyncController.IsSuppressingPuppetVacRelease)
                {
                    // WeaponVacuum.Expel_Postfix will send the single authoritative release with launch velocity
                    return;
                }
                if (WorldSyncController.Instance != null)
                {
                    Vector3 vel = _rb != null ? _rb.velocity : Vector3.zero;
                    Vector3 clampedVel = vel;
                    Vector3 safePos = WorldSyncController.ClampSafeSpawnPosition(transform.position, ref clampedVel);
                    // Preserve full throw velocity for crates so point-blank throws still break on Host impact
                    Vector3 sendVel = WorldSyncController.IsCrateIdent(Identifiable.GetId(gameObject)) ? vel : clampedVel;
                    transform.position = safePos;
                    WorldSyncController.Instance.ReleaseActorOwnership(HostActorId, safePos, transform.rotation, sendVel);
                }
                SetLocalOwnership(false);
                _targetPos = transform.position;
                _targetRot = transform.rotation;
            }
        }

        /// <summary>
        /// Centralized per-frame tick driven by ActorSyncModule (avoids hundreds of separate MonoBehaviour.Update calls).
        /// </summary>
        public void TickPuppet(float dt, float now)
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

            // Fast safety check only when owned or currently interacting with a Vacpack/joint
            if (IsLocallyOwned || (_vac != null && (_vac.isHeld() || _vac.isCaptive())))
            {
                OnVacuumStateChanged();
            }

            if (IsLocallyOwned)
            {
                _lastOwnedTime = now;
                if (now >= _nextOwnerSendTime && WorldSyncController.Instance != null)
                {
                    _nextOwnerSendTime = now + 0.033f; // 30 Hz while vacuuming
                    WorldSyncController.Instance.SendOwnedActorUpdate(HostActorId, transform.position, transform.rotation);
                }
                return;
            }

            if (!_hasSnapshot) return;

            if (_rb != null && !_rb.isKinematic)
            {
                if (_rb.useGravity) _rb.useGravity = false;
                if (_rb.constraints != RigidbodyConstraints.FreezeAll)
                {
                    _rb.constraints = RigidbodyConstraints.FreezeAll;
                }
                _rb.velocity = Vector3.zero;
                _rb.angularVelocity = Vector3.zero;
            }

            float t = 1f - Mathf.Exp(-20f * dt);
            Vector3 goalPos = _targetPos;
            if (_estVel.sqrMagnitude > 0.01f)
            {
                goalPos += _estVel * Mathf.Clamp(now - _lastTargetTime, 0f, 0.06f);
            }

            if ((transform.position - _targetPos).sqrMagnitude > 144f)
            {
                transform.position = _targetPos;
            }
            else
            {
                transform.position = Vector3.Lerp(transform.position, goalPos, t);
            }

            transform.rotation = Quaternion.Slerp(transform.rotation, _targetRot, t);
        }
    }
}
