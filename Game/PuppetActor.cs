using SlimeRancherMP.Core;
using UnityEngine;

namespace SlimeRancherMP.Game
{
    /// <summary>
    /// Controls a client-side synced actor (slime, plort, food) in puppet mode.
    /// Disables local gravity/drift when controlled by the authority, and sends
    /// authoritative position updates while the local client holds Vacpack ownership.
    /// </summary>
    public sealed class PuppetActor : MonoBehaviour
    {
        public long HostActorId { get; set; }
        public bool IsLocallyOwned { get; set; }

        private Vector3 _targetPos;
        private Quaternion _targetRot;
        private bool _hasSnapshot;
        private float _nextOwnerSendTime;

        private Rigidbody _rb;
        private Vacuumable _vac;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _vac = GetComponent<Vacuumable>();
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

        public void SetLocalOwnership(bool owned)
        {
            IsLocallyOwned = owned;
            if (_rb != null)
            {
                _rb.useGravity = owned;
            }
        }

        private void Update()
        {
            if (!SessionAuthority.IsClientMode)
            {
                if (_rb != null && !_rb.useGravity) _rb.useGravity = true;
                return;
            }

            if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null && GameContext.Instance.AutoSaveDirector.IsLoadingGame())
            {
                return;
            }

            bool heldOrCaptive = _vac != null && (_vac.isCaptive() || _vac.isHeld());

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
