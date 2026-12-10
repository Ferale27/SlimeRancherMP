using System;
using System.Collections.Generic;
using UnityEngine;

namespace SlimeRancherMP.Game
{
    /// <summary>
    /// Visual representation of a remote rancher using Beatrix's official 3D model
    /// with accurate eye-level scaling, velocity/direction-aware leg stride,
    /// jump/fall/jetpack/landing animations, and first-person-matched vacpack motion.
    /// </summary>
    public sealed class RemotePlayerAvatar : MonoBehaviour
    {
        public const byte FlagVacSuck = 1 << 0;
        public const byte FlagVacShoot = 1 << 1;
        public const byte FlagVacHolding = 1 << 2;
        public const byte FlagSprinting = 1 << 3;
        public const byte FlagGrounded = 1 << 4;
        public const byte FlagJetpacking = 1 << 5;
        public const byte FlagJumping = 1 << 6;
        public const byte FlagHasExtendedState = 1 << 7;

        public int PlayerId { get; private set; }
        public string PlayerName { get; private set; }

        private Vector3 _targetPos;
        private Vector3 _prevTargetPos;
        private float _lastSnapshotTime;
        private float _targetYaw;
        private float _targetPitch;
        private float _smoothPitch;
        private byte _animFlags = FlagGrounded;
        private Vector3 _syncedVel;
        private bool _hasSnapshot;

        private Transform _modelRoot;
        private Transform _officialInstance;
        private GameObject _fallbackRoot;
        private GameObject _vacFxObj;
        private GameObject _cachedShootFxPrefab;
        private bool _usingOfficialModel;
        private float _nextModelRetryTime;
        private float _nextVacFxRetryTime;
        private bool _pendingShootFx;
        private float _spiralColorVal = 0.5f;
        private readonly List<Renderer> _vacColorRenderers = new List<Renderer>();
        private readonly List<Material> _fallbackMaterials = new List<Material>();
        private MaterialPropertyBlock _vacColorPropBlock;
        private Camera _cachedMainCam;
        private CapsuleCollider _triggerCollider;
        private Rigidbody _kinematicRb;
        private static readonly int PropSpiralColor = Shader.PropertyToID("_SpiralColor");
        private static readonly int AnimHashActive = Animator.StringToHash("active");
        private static readonly int AnimHashVacMode = Animator.StringToHash("vacMode");
        private static readonly int AnimHashHolding = Animator.StringToHash("holding");
        private static readonly int AnimHashSprinting = Animator.StringToHash("sprinting");
        private static float _nextBeatrixScanTime;

        private Vector3 _modelBaseLocalPos;
        private Quaternion _modelBaseLocalRot = Quaternion.identity;
        private Vector3 _instanceBaseLocalPos;

        // Motion & animation state
        private Vector3 _packetVel;
        private Vector3 _smoothWorldVel;
        private Vector3 _smoothLocalVel;
        private float _smoothVelY;
        private float _smoothTurnRate;
        private float _prevYaw;
        private float _walkPhase;
        private float _smoothForwardSign = 1f;

        private float _airBlend;
        private float _jetpackBlend;
        private float _sprintBlend;
        private float _vacAimBlend;
        private float _vacSuckBlend;
        private float _vacHoldBlend;

        private bool _wasGrounded = true;
        private float _airborneDuration;
        private float _airMaxFallSpeed;
        private float _jumpTakeoffTimer;
        private float _landSquashTimer;
        private float _landImpactStrength;
        private float _shootRecoilTimer;
        private float _shootRepeatTimer;
        private bool _prevShootFlag;
        private float _vacSpiralAngle;
        private Quaternion _vacFxBaseLocalRot = Quaternion.identity;

        // Discovered skeleton bones on Beatrix (*J rig + Bip001 fallbacks)
        private Transform _pelvis;
        private Transform _spine;
        private Transform _chest;
        private Transform _neck;
        private Transform _head;
        private Transform _eyeL;
        private Transform _eyeR;
        private Transform _clavicleL;
        private Transform _upperArmL;
        private Transform _forearmL;
        private Transform _wristL;
        private Transform _clavicleR;
        private Transform _upperArmR;
        private Transform _forearmR;
        private Transform _wristR;
        private Transform _thighL;
        private Transform _calfL;
        private Transform _footL;
        private Transform _toeL;
        private Transform _thighR;
        private Transform _calfR;
        private Transform _footR;
        private Transform _toeR;

        // Vacpack bones
        private Transform _vacBone;
        private Transform _vacBarrelBone;
        private Transform _vacSpiralBone;
        private Transform _vacTriggerBone;
        private Transform _vacHandleBone;
        private Vector3 _vacBarrelBaseScale = Vector3.one;

        // Any native Animator on BeatrixOfficial that already exposes WeaponVacuum-like parameters
        private struct VacAnimatorBinding
        {
            public Animator Anim;
            public bool HasActive;
            public bool HasVacMode;
            public bool HasHolding;
            public bool HasSprinting;
        }
        private readonly List<VacAnimatorBinding> _vacAnimators = new List<VacAnimatorBinding>();

        private TextMesh _nameText;
        private Transform _nameTransform;

        private static GameObject _cachedBeatrixPrefab;
        private static bool _loggedBonesOnce;

        private static readonly Color[] Palette = new Color[]
        {
            new Color(0.95f, 0.35f, 0.58f), // Beatrix Pink
            new Color(0.25f, 0.78f, 0.92f), // Cyan
            new Color(0.98f, 0.72f, 0.22f), // Honey Gold
            new Color(0.55f, 0.88f, 0.38f), // Rad Green
            new Color(0.72f, 0.45f, 0.95f), // Tabby/Violet
        };

        public static RemotePlayerAvatar Create(int playerId, string playerName, Vector3 initialPos)
        {
            GameObject root = new GameObject("SRMP_RemotePlayer_" + playerId);
            DontDestroyOnLoad(root);
            root.transform.position = initialPos;

            RemotePlayerAvatar avatar = root.AddComponent<RemotePlayerAvatar>();
            avatar.Initialize(playerId, playerName, initialPos);
            return avatar;
        }

        private void Initialize(int playerId, string playerName, Vector3 initialPos)
        {
            PlayerId = playerId;
            PlayerName = string.IsNullOrEmpty(playerName) ? ("Rancher " + playerId) : playerName;
            _targetPos = initialPos;
            _prevTargetPos = initialPos;
            _lastSnapshotTime = Time.realtimeSinceStartup;
            _hasSnapshot = false;

            GameObject modelRootObj = new GameObject("ModelRoot");
            modelRootObj.transform.SetParent(transform, false);
            _modelRoot = modelRootObj.transform;
            _modelBaseLocalPos = Vector3.zero;
            _modelBaseLocalRot = Quaternion.identity;

            // Lightweight trigger collider + kinematic rigidbody on IgnoreRaycast layer (2)
            // so SR1 triggers (GoldSlimeFlee, SpawnerTrigger) detect remote players on Host
            // without physical pushback or raycast interference.
            gameObject.layer = 2;
            _triggerCollider = gameObject.AddComponent<CapsuleCollider>();
            _triggerCollider.isTrigger = true;
            _triggerCollider.center = new Vector3(0f, 0.95f, 0f);
            _triggerCollider.radius = 0.55f;
            _triggerCollider.height = 1.9f;
            _kinematicRb = gameObject.AddComponent<Rigidbody>();
            _kinematicRb.isKinematic = true;
            _kinematicRb.useGravity = false;
            _vacColorPropBlock = new MaterialPropertyBlock();

            // Floating nameplate above head (adjusted dynamically after scaling)
            GameObject labelObj = new GameObject("Nameplate");
            labelObj.transform.SetParent(transform, false);
            labelObj.transform.localPosition = new Vector3(0f, 2.35f, 0f);
            _nameTransform = labelObj.transform;

            _nameText = labelObj.AddComponent<TextMesh>();
            _nameText.text = PlayerName;
            _nameText.alignment = TextAlignment.Center;
            _nameText.anchor = TextAnchor.MiddleCenter;
            _nameText.characterSize = 0.075f;
            _nameText.fontSize = 36;
            _nameText.color = Color.white;

            if (!TryBuildOfficialBeatrix())
            {
                BuildFallbackModel();
            }

            TryBuildOfficialVacFX();
        }

        private void OnDestroy()
        {
            DestroyFallbackMaterials();
            _vacColorRenderers.Clear();
            _vacAnimators.Clear();
        }

        private void DestroyFallbackMaterials()
        {
            for (int i = 0; i < _fallbackMaterials.Count; i++)
            {
                if (_fallbackMaterials[i] != null)
                {
                    Destroy(_fallbackMaterials[i]);
                }
            }
            _fallbackMaterials.Clear();
        }

        private void TryBuildOfficialVacFX()
        {
            if (_vacFxObj != null && _cachedShootFxPrefab != null) return;
            if (SceneContext.Instance == null || SceneContext.Instance.Player == null) return;

            WeaponVacuum localVac = SceneContext.Instance.Player.GetComponentInChildren<WeaponVacuum>();
            if (localVac == null) return;

            if (_cachedShootFxPrefab == null && localVac.shootFX != null)
            {
                _cachedShootFxPrefab = localVac.shootFX;
            }

            if (_vacFxObj == null && localVac.vacFX != null)
            {
                try
                {
                    GameObject fx = Instantiate(localVac.vacFX);
                    fx.name = "SRMP_VacSuctionFX";
                    SetLayerRecursively(fx, 0);

                    Collider[] cols = fx.GetComponentsInChildren<Collider>(true);
                    for (int i = 0; i < cols.Length; i++) Destroy(cols[i]);
                    AudioSource[] audios = fx.GetComponentsInChildren<AudioSource>(true);
                    for (int i = 0; i < audios.Length; i++) Destroy(audios[i]);
                    Light[] lights = fx.GetComponentsInChildren<Light>(true);
                    for (int i = 0; i < lights.Length; i++) Destroy(lights[i]);

                    fx.transform.SetParent(_modelRoot, false);

                    // Compute exact orientation offset of vacFX relative to WeaponVacuum's real suction axis
                    // (vacOrigin.transform.up) so intermediate parent rotations on 'vac shape' never tilt the vortex.
                    Vector3 aimFwd = localVac.vacOrigin != null
                        ? localVac.vacOrigin.transform.up
                        : (Camera.main != null ? Camera.main.transform.forward : localVac.transform.forward);
                    if (aimFwd.sqrMagnitude < 0.0001f) aimFwd = Vector3.forward;
                    aimFwd.Normalize();

                    Vector3 playerUp = SceneContext.Instance.Player.transform.up;
                    Vector3 aimUp = Vector3.ProjectOnPlane(playerUp, aimFwd);
                    if (aimUp.sqrMagnitude < 0.0001f)
                    {
                        aimUp = localVac.vacOrigin != null ? localVac.vacOrigin.transform.forward : Vector3.up;
                    }
                    Quaternion aimBasis = Quaternion.LookRotation(aimFwd, aimUp.normalized);
                    _vacFxBaseLocalRot = Quaternion.Inverse(aimBasis) * localVac.vacFX.transform.rotation;

                    float fxScale = _officialInstance != null ? _officialInstance.localScale.x : 1f;
                    fx.transform.localScale = Vector3.one * fxScale;
                    fx.SetActive(false);
                    _vacFxObj = fx;

                    Plugin.Log.LogInfo(string.Format(
                        "[SRMP] vacFX clonado (parent={0}, baseOffsetRot={1}, scale={2:0.00}).",
                        localVac.vacFX.transform.parent != null ? localVac.vacFX.transform.parent.name : "null",
                        _vacFxBaseLocalRot.eulerAngles,
                        fxScale));
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[SRMP] No se pudo clonar vacFX oficial: " + ex.Message);
                }
            }
        }

        private bool TryBuildOfficialBeatrix()
        {
            GameObject prefab = FindBeatrixPrefab();
            if (prefab == null) return false;

            try
            {
                GameObject instance = Instantiate(prefab);
                instance.name = "BeatrixOfficial";
                instance.SetActive(true);

                // Detect facing direction from the rig's own BeatrixCamera before stripping it
                Vector3 faceDirLocal = Vector3.forward;
                Camera[] cams = instance.GetComponentsInChildren<Camera>(true);
                Renderer[] rawRends = instance.GetComponentsInChildren<Renderer>(true);

                if (cams != null && cams.Length > 0 && rawRends != null && rawRends.Length > 0)
                {
                    Bounds rawBounds = ComputeCharacterBounds(rawRends);
                    Vector3 camDir = cams[0].transform.position - rawBounds.center;
                    camDir.y = 0f;
                    if (camDir.sqrMagnitude > 0.001f)
                    {
                        faceDirLocal = camDir.normalized;
                    }
                }

                // Strip UI cameras, audio listeners, lights, canvases, and colliders
                if (cams != null)
                {
                    for (int i = 0; i < cams.Length; i++) Destroy(cams[i]);
                }
                AudioListener[] listeners = instance.GetComponentsInChildren<AudioListener>(true);
                for (int i = 0; i < listeners.Length; i++) Destroy(listeners[i]);

                Light[] lights = instance.GetComponentsInChildren<Light>(true);
                for (int i = 0; i < lights.Length; i++) Destroy(lights[i]);

                Canvas[] canvases = instance.GetComponentsInChildren<Canvas>(true);
                for (int i = 0; i < canvases.Length; i++) Destroy(canvases[i]);

                Collider[] cols = instance.GetComponentsInChildren<Collider>(true);
                for (int i = 0; i < cols.Length; i++) Destroy(cols[i]);

                SetLayerRecursively(instance, 0);

                // Ensure Animators keep animating and cache any Vacpack parameters
                _vacAnimators.Clear();
                Animator[] animators = instance.GetComponentsInChildren<Animator>(true);
                for (int i = 0; i < animators.Length; i++)
                {
                    Animator a = animators[i];
                    if (a == null) continue;
                    a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    a.applyRootMotion = false;

                    VacAnimatorBinding binding = new VacAnimatorBinding { Anim = a };
                    if (a.runtimeAnimatorController != null)
                    {
                        AnimatorControllerParameter[] pars = a.parameters;
                        for (int p = 0; p < pars.Length; p++)
                        {
                            string pName = pars[p].name;
                            if (pName == "active") binding.HasActive = true;
                            else if (pName == "vacMode") binding.HasVacMode = true;
                            else if (pName == "holding") binding.HasHolding = true;
                            else if (pName == "sprinting") binding.HasSprinting = true;
                        }
                    }
                    if (binding.HasActive || binding.HasVacMode || binding.HasHolding || binding.HasSprinting)
                    {
                        _vacAnimators.Add(binding);
                    }
                }

                instance.transform.SetParent(_modelRoot, false);
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.FromToRotation(faceDirLocal, Vector3.forward);
                instance.transform.localScale = Vector3.one;

                Renderer[] rends = instance.GetComponentsInChildren<Renderer>(true);
                if (rends == null || rends.Length == 0)
                {
                    Destroy(instance);
                    return false;
                }

                // Prevent SkinnedMeshRenderer frustum culling/flickering and collect _SpiralColor renderers
                // using sharedMaterials + MaterialPropertyBlock (zero Material clones / GPU leaks).
                _vacColorRenderers.Clear();
                VacColorAnimator[] colorAnims = instance.GetComponentsInChildren<VacColorAnimator>(true);
                for (int i = 0; i < colorAnims.Length; i++)
                {
                    if (colorAnims[i] != null) colorAnims[i].enabled = false;
                }

                List<string> rendLogs = new List<string>();
                for (int i = 0; i < rends.Length; i++)
                {
                    Renderer r = rends[i];
                    if (r == null) continue;
                    SkinnedMeshRenderer smr = r as SkinnedMeshRenderer;
                    if (smr != null) smr.updateWhenOffscreen = true;

                    Material[] sharedMats = r.sharedMaterials;
                    bool hasSpiral = false;
                    for (int m = 0; m < sharedMats.Length; m++)
                    {
                        if (sharedMats[m] != null && sharedMats[m].HasProperty(PropSpiralColor))
                        {
                            hasSpiral = true;
                            break;
                        }
                    }
                    if (hasSpiral)
                    {
                        _vacColorRenderers.Add(r);
                    }

                    if (!_loggedBonesOnce)
                    {
                        string rootBoneName = (smr != null && smr.rootBone != null) ? smr.rootBone.name : "-";
                        rendLogs.Add(string.Format("{0}[root={1},spiral={2}]", r.name, rootBoneName, hasSpiral));
                    }
                }
                if (!_loggedBonesOnce && rendLogs.Count > 0)
                {
                    Plugin.Log.LogInfo("[SRMP] Renderers Beatrix (" + rendLogs.Count + "): " + string.Join(", ", rendLogs.ToArray()));
                }

                DiscoverBones(instance);

                Bounds b = ComputeCharacterBounds(rends);
                float rawHeight = Mathf.Max(0.1f, b.size.y);

                // Match Beatrix's eye level to slightly above the local first-person camera eye height
                // so other players never look abnormally short from first-person view.
                float localEyeHeight = GetLocalPlayerEyeHeight();
                float targetEyeHeight = Mathf.Clamp(localEyeHeight * 1.08f, 1.86f, 2.04f);

                float scaleFactor = 2.06f / rawHeight;
                Transform eyeRef = _eyeL != null ? _eyeL : (_eyeR != null ? _eyeR : _head);
                if (eyeRef != null)
                {
                    float eyeAboveFeet = eyeRef.position.y - b.min.y;
                    if (eyeAboveFeet > 0.35f * rawHeight && eyeAboveFeet <= rawHeight * 1.05f)
                    {
                        scaleFactor = targetEyeHeight / eyeAboveFeet;
                    }
                }

                // Keep final total visual height within a natural proportion
                float minScale = 1.96f / rawHeight;
                float maxScale = 2.24f / rawHeight;
                scaleFactor = Mathf.Clamp(scaleFactor, minScale, maxScale);
                if (scaleFactor < 0.05f || scaleFactor > 20f) scaleFactor = 1f;

                instance.transform.localScale = Vector3.one * scaleFactor;
                b = ComputeCharacterBounds(rends);

                Vector3 centerRef = b.center;
                if (_footL != null && _footR != null)
                {
                    centerRef = (_footL.position + _footR.position) * 0.5f;
                }
                else if (_thighL != null && _thighR != null)
                {
                    centerRef = (_thighL.position + _thighR.position) * 0.5f;
                }
                else if (_pelvis != null)
                {
                    centerRef = _pelvis.position;
                }
                Vector3 offsetWorld = _modelRoot.position - new Vector3(centerRef.x, b.min.y, centerRef.z);
                instance.transform.position += offsetWorld;
                _officialInstance = instance.transform;
                _instanceBaseLocalPos = _officialInstance.localPosition;

                if (_nameTransform != null)
                {
                    _nameTransform.localPosition = new Vector3(0f, Mathf.Max(2.25f, b.size.y + 0.32f), 0f);
                }

                if (_fallbackRoot != null)
                {
                    Destroy(_fallbackRoot);
                    _fallbackRoot = null;
                    DestroyFallbackMaterials();
                }

                _usingOfficialModel = true;
                Plugin.Log.LogInfo(string.Format(
                    "[SRMP] Modelo oficial de Beatrix cargado para jugador #{0} (escala={1:0.00}, altura={2:0.00}m, renderers={3}).",
                    PlayerId, scaleFactor, b.size.y, rends.Length));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] No se pudo instanciar Beatrix oficial: " + ex.Message);
                return false;
            }
        }

        private static float GetLocalPlayerEyeHeight()
        {
            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                GameObject player = SceneContext.Instance.Player;
                vp_FPCamera cam = player.GetComponentInChildren<vp_FPCamera>();
                if (cam != null)
                {
                    float offset = cam.PositionOffset.y;
                    if (offset > 1.2f && offset < 2.2f) return offset;
                    float worldDiff = cam.transform.position.y - player.transform.position.y;
                    if (worldDiff > 1.2f && worldDiff < 2.2f) return worldDiff;
                }
            }
            return 1.75f;
        }

        private void DiscoverBones(GameObject root)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            List<string> foundNames = new List<string>();

            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null) continue;
                string n = t.name;
                string low = n.ToLowerInvariant();

                if (low.EndsWith("j") || low.Contains("bip") || low.Contains("bone_"))
                {
                    if (!low.Contains("index") && !low.Contains("middle") && !low.Contains("ring") && !low.Contains("pinkie") && !low.Contains("thumb"))
                    {
                        foundNames.Add(n);
                    }
                }

                // Exact Beatrix *J rig names first, with Bip001 fallbacks
                if (_pelvis == null && (low == "mainhipj" || low == "pelvisj" || low.Contains("pelvis"))) _pelvis = t;
                else if (_spine == null && (low == "spine01j" || low == "bip001 spine" || low.EndsWith("spine"))) _spine = t;
                else if (_chest == null && (low == "spine03j" || low == "spine02j" || low.Contains("spine1") || low.Contains("chest"))) _chest = t;
                else if (_neck == null && (low == "neckj" || low.Contains("neck"))) _neck = t;
                else if (_head == null && (low == "headj" || (low.Contains("head") && !low.Contains("mesh") && !low.Contains("tip")))) _head = t;
                else if (_eyeL == null && low == "leyej") _eyeL = t;
                else if (_eyeR == null && low == "reyej") _eyeR = t;
                else if (_clavicleL == null && (low == "lclaviclej" || low.Contains("l clavicle"))) _clavicleL = t;
                else if (_upperArmL == null && (low == "lshoulderj" || low.Contains("l upperarm"))) _upperArmL = t;
                else if (_forearmL == null && (low == "lelbowj" || low == "lforearmj" || low.Contains("l forearm"))) _forearmL = t;
                else if (_wristL == null && (low == "lwristj" || low.Contains("l hand"))) _wristL = t;
                else if (_clavicleR == null && (low == "rclaviclej" || low.Contains("r clavicle"))) _clavicleR = t;
                else if (_upperArmR == null && (low == "rshoulderj" || low.Contains("r upperarm"))) _upperArmR = t;
                else if (_forearmR == null && (low == "relbowj" || low == "rforearmj" || low.Contains("r forearm"))) _forearmR = t;
                else if (_wristR == null && (low == "rwristj" || low.Contains("r hand"))) _wristR = t;
                else if (_thighL == null && (low == "lhipj" || low.Contains("l thigh") || low.Contains("l upleg"))) _thighL = t;
                else if (_calfL == null && (low == "lkneej" || low.Contains("l calf") || low.Contains("l shin"))) _calfL = t;
                else if (_footL == null && (low == "lanklej" || low.Contains("l foot"))) _footL = t;
                else if (_toeL == null && (low == "lballj" || low == "ltoej")) _toeL = t;
                else if (_thighR == null && (low == "rhipj" || low.Contains("r thigh") || low.Contains("r upleg"))) _thighR = t;
                else if (_calfR == null && (low == "rkneej" || low.Contains("r calf") || low.Contains("r shin"))) _calfR = t;
                else if (_footR == null && (low == "ranklej" || low.Contains("r foot"))) _footR = t;
                else if (_toeR == null && (low == "rballj" || low == "rtoej")) _toeR = t;
                else if (_vacBone == null && low == "bone_vac") _vacBone = t;
                else if (_vacBarrelBone == null && low.Contains("bone_barrel")) _vacBarrelBone = t;
                else if (_vacSpiralBone == null && low.Contains("bone_spiral")) _vacSpiralBone = t;
                else if (_vacTriggerBone == null && low.Contains("bone_trigger")) _vacTriggerBone = t;
                else if (_vacHandleBone == null && low.Contains("bone_handle")) _vacHandleBone = t;
            }

            if (_vacBarrelBone != null)
            {
                _vacBarrelBaseScale = _vacBarrelBone.localScale;
            }

            if (!_loggedBonesOnce)
            {
                _loggedBonesOnce = true;
                Plugin.Log.LogInfo("[SRMP] Huesos Beatrix detectados (" + foundNames.Count + "): " + string.Join(", ", foundNames.ToArray()));
                Plugin.Log.LogInfo(string.Format(
                    "[SRMP] Rig asignado -> Pelvis={0}, Spine={1}, ArmL={2}/{3}, ArmR={4}/{5}, LegL={6}/{7}/{8}, LegR={9}/{10}/{11}, Vac={12}/{13}/{14}",
                    _pelvis != null ? _pelvis.name : "null",
                    _spine != null ? _spine.name : "null",
                    _upperArmL != null ? _upperArmL.name : "null",
                    _forearmL != null ? _forearmL.name : "null",
                    _upperArmR != null ? _upperArmR.name : "null",
                    _forearmR != null ? _forearmR.name : "null",
                    _thighL != null ? _thighL.name : "null",
                    _calfL != null ? _calfL.name : "null",
                    _footL != null ? _footL.name : "null",
                    _thighR != null ? _thighR.name : "null",
                    _calfR != null ? _calfR.name : "null",
                    _footR != null ? _footR.name : "null",
                    _vacBone != null ? _vacBone.name : "null",
                    _vacBarrelBone != null ? _vacBarrelBone.name : "null",
                    _vacSpiralBone != null ? _vacSpiralBone.name : "null"));
            }
        }

        private static GameObject FindBeatrixPrefab()
        {
            if (_cachedBeatrixPrefab != null) return _cachedBeatrixPrefab;
            if (Levels.isSpecial()) return null;

            float now = Time.realtimeSinceStartup;
            if (now < _nextBeatrixScanTime) return null;
            _nextBeatrixScanTime = now + 2.0f;

            RanchHouseUI[] houseUis = Resources.FindObjectsOfTypeAll<RanchHouseUI>();
            for (int i = 0; i < houseUis.Length; i++)
            {
                if (houseUis[i] != null && houseUis[i].beatrixPrefab != null)
                {
                    _cachedBeatrixPrefab = houseUis[i].beatrixPrefab;
                    return _cachedBeatrixPrefab;
                }
            }

            GameObject[] allGos = Resources.FindObjectsOfTypeAll<GameObject>();
            for (int i = 0; i < allGos.Length; i++)
            {
                GameObject go = allGos[i];
                if (go == null) continue;
                if (go.name == "BeatrixWithCamSetup" || go.name == "Beatrix")
                {
                    Renderer r = go.GetComponentInChildren<Renderer>(true);
                    if (r != null)
                    {
                        _cachedBeatrixPrefab = go;
                        return _cachedBeatrixPrefab;
                    }
                }
            }

            return null;
        }

        private void BuildFallbackModel()
        {
            _fallbackRoot = new GameObject("FallbackAvatar");
            _fallbackRoot.transform.SetParent(_modelRoot, false);

            Color suitColor = Palette[Math.Abs(PlayerId) % Palette.Length];
            Color skinColor = new Color(0.88f, 0.68f, 0.56f);

            CreatePrimitivePart("Body", PrimitiveType.Capsule, _fallbackRoot.transform,
                new Vector3(0f, 1.0f, 0f), new Vector3(0.72f, 0.98f, 0.72f), suitColor);
            CreatePrimitivePart("Head", PrimitiveType.Sphere, _fallbackRoot.transform,
                new Vector3(0f, 1.92f, 0f), new Vector3(0.52f, 0.52f, 0.52f), skinColor);

            _usingOfficialModel = false;
        }

        private static Bounds ComputeCharacterBounds(Renderer[] rends)
        {
            Bounds combined = new Bounds();
            bool hasAny = false;
            for (int i = 0; i < rends.Length; i++)
            {
                Renderer r = rends[i];
                if (r == null || !r.enabled) continue;
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;

                if (!hasAny)
                {
                    combined = r.bounds;
                    hasAny = true;
                }
                else
                {
                    combined.Encapsulate(r.bounds);
                }
            }

            if (hasAny) return combined;
            return ComputeCombinedBounds(rends);
        }

        private static Bounds ComputeCombinedBounds(Renderer[] rends)
        {
            Bounds combined = new Bounds();
            bool hasAny = false;
            for (int i = 0; i < rends.Length; i++)
            {
                if (rends[i] == null) continue;
                if (!hasAny)
                {
                    combined = rends[i].bounds;
                    hasAny = true;
                }
                else
                {
                    combined.Encapsulate(rends[i].bounds);
                }
            }
            return combined;
        }

        private static void SetLayerRecursively(GameObject obj, int layer)
        {
            obj.layer = layer;
            Transform tr = obj.transform;
            for (int i = 0; i < tr.childCount; i++)
            {
                SetLayerRecursively(tr.GetChild(i).gameObject, layer);
            }
        }

        private GameObject CreatePrimitivePart(string name, PrimitiveType primitive, Transform parent, Vector3 localPos, Vector3 localScale, Color color)
        {
            GameObject go = GameObject.CreatePrimitive(primitive);
            go.name = name;
            Collider col = go.GetComponent<Collider>();
            if (col != null) Destroy(col);

            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = localScale;

            Renderer rend = go.GetComponent<Renderer>();
            if (rend != null)
            {
                Shader shader = Shader.Find("Standard");
                if (shader == null) shader = Shader.Find("Diffuse");
                if (shader != null)
                {
                    Material mat = new Material(shader);
                    mat.color = color;
                    rend.sharedMaterial = mat;
                    _fallbackMaterials.Add(mat);
                }
            }
            return go;
        }

        public void SetName(string newName)
        {
            if (string.IsNullOrEmpty(newName)) return;
            PlayerName = newName;
            if (_nameText != null) _nameText.text = newName;
        }

        public void ApplySnapshot(Vector3 pos, float yaw, float pitch, bool vacActive)
        {
            byte flags = (byte)((vacActive ? FlagVacSuck : 0) | FlagGrounded);
            ApplySnapshot(pos, yaw, pitch, flags, Vector3.zero);
        }

        public void ApplySnapshot(Vector3 pos, float yaw, float pitch, byte animFlags, Vector3 syncedVel)
        {
            float now = Time.realtimeSinceStartup;
            float dtPkt = Mathf.Max(0.015f, now - _lastSnapshotTime);

            if (_hasSnapshot && dtPkt < 0.6f && Vector3.Distance(_targetPos, pos) < 12f)
            {
                _packetVel = Vector3.ClampMagnitude((pos - _targetPos) / dtPkt, 22f);
            }
            else
            {
                _packetVel = Vector3.zero;
            }

            _prevTargetPos = _targetPos;
            _targetPos = pos;
            _lastSnapshotTime = now;
            _targetYaw = yaw;
            _targetPitch = pitch;
            _animFlags = animFlags;
            _syncedVel = syncedVel;

            bool hasExtended = (animFlags & FlagHasExtendedState) != 0;
            bool isSucking = (animFlags & FlagVacSuck) != 0;
            bool isShooting = (animFlags & FlagVacShoot) != 0;
            bool isJumping = (animFlags & FlagJumping) != 0;
            bool isGrounded = hasExtended ? ((animFlags & FlagGrounded) != 0) : (Mathf.Abs(_packetVel.y) < 0.8f);

            if (isShooting && !_prevShootFlag)
            {
                _shootRecoilTimer = 0.20f;
                _pendingShootFx = true;
                _shootRepeatTimer = 0.16f;
            }
            _prevShootFlag = isShooting;

            if (isJumping && _wasGrounded)
            {
                _jumpTakeoffTimer = 0.25f;
            }

            if (!_wasGrounded && isGrounded && _airborneDuration > 0.12f)
            {
                _landSquashTimer = 0.24f;
                _landImpactStrength = Mathf.Clamp(_airMaxFallSpeed / 12f, 0.35f, 1.0f);
                _airMaxFallSpeed = 0f;
            }
            _wasGrounded = isGrounded;

            if (!_hasSnapshot)
            {
                transform.position = pos;
                transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                _prevYaw = yaw;
                _smoothPitch = pitch;
                _hasSnapshot = true;
            }
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (!_usingOfficialModel && now >= _nextModelRetryTime)
            {
                _nextModelRetryTime = now + 2.0f;
                TryBuildOfficialBeatrix();
            }
            if ((_vacFxObj == null || _cachedShootFxPrefab == null) && now >= _nextVacFxRetryTime && SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                _nextVacFxRetryTime = now + 2.0f;
                TryBuildOfficialVacFX();
            }

            float dt = Time.deltaTime;
            if (dt <= 0.00001f) return;

            bool hasExtended = (_animFlags & FlagHasExtendedState) != 0;
            float timeSinceSnap = now - _lastSnapshotTime;
            Vector3 desiredPos = _targetPos;
            if (hasExtended && timeSinceSnap < 0.16f && _syncedVel.sqrMagnitude > 0.01f)
            {
                desiredPos += Vector3.ClampMagnitude(_syncedVel, 22f) * (Mathf.Clamp(timeSinceSnap, 0f, 0.10f) * 0.6f);
            }

            float posBlend = 1f - Mathf.Exp(-18f * dt);
            float rotBlend = 1f - Mathf.Exp(-20f * dt);
            Vector3 prevPos = transform.position;

            if (Vector3.Distance(prevPos, _targetPos) > 15f)
            {
                transform.position = _targetPos;
                _smoothWorldVel = Vector3.zero;
            }
            else
            {
                transform.position = Vector3.Lerp(prevPos, desiredPos, posBlend);
            }

            Quaternion targetRot = Quaternion.Euler(0f, _targetYaw, 0f);
            transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, rotBlend);
            _smoothPitch = Mathf.LerpAngle(_smoothPitch, _targetPitch, 1f - Mathf.Exp(-22f * dt));

            float currentYaw = transform.eulerAngles.y;
            float deltaYaw = Mathf.DeltaAngle(_prevYaw, currentYaw) / dt;
            _prevYaw = currentYaw;
            _smoothTurnRate = Mathf.Lerp(_smoothTurnRate, Mathf.Clamp(deltaYaw, -260f, 260f), Mathf.Clamp01(dt * 9f));

            // Use authoritative synced velocity when present; fallback to packet/transform delta
            Vector3 rawRenderVel = (transform.position - prevPos) / dt;
            Vector3 desiredVel = hasExtended ? Vector3.Lerp(_packetVel, _syncedVel, 0.72f) : Vector3.Lerp(rawRenderVel, _packetVel, 0.55f);
            if ((now - _lastSnapshotTime) > 0.35f)
            {
                desiredVel = Vector3.zero;
            }
            _smoothWorldVel = Vector3.Lerp(_smoothWorldVel, desiredVel, Mathf.Clamp01(dt * 12f));
            _smoothVelY = Mathf.Lerp(_smoothVelY, Mathf.Clamp(desiredVel.y, -22f, 22f), Mathf.Clamp01(dt * 14f));

            Vector3 localHorizVel = transform.InverseTransformDirection(new Vector3(_smoothWorldVel.x, 0f, _smoothWorldVel.z));
            _smoothLocalVel = Vector3.Lerp(_smoothLocalVel, localHorizVel, Mathf.Clamp01(dt * 14f));
            float horizSpeed = new Vector2(_smoothLocalVel.x, _smoothLocalVel.z).magnitude;

            bool isGrounded = hasExtended ? ((_animFlags & FlagGrounded) != 0) : (Mathf.Abs(_smoothVelY) < 0.85f);
            bool isJetpacking = (_animFlags & FlagJetpacking) != 0;
            bool isSprinting = (_animFlags & FlagSprinting) != 0;
            bool isSucking = (_animFlags & FlagVacSuck) != 0;
            bool isShooting = (_animFlags & FlagVacShoot) != 0;
            bool isHolding = (_animFlags & FlagVacHolding) != 0;

            if (!isGrounded)
            {
                _airborneDuration += dt;
                if (-_smoothVelY > _airMaxFallSpeed)
                {
                    _airMaxFallSpeed = -_smoothVelY;
                }
            }
            else
            {
                _airborneDuration = 0f;
            }

            if (_jumpTakeoffTimer > 0f) _jumpTakeoffTimer = Mathf.Max(0f, _jumpTakeoffTimer - dt);
            if (_landSquashTimer > 0f) _landSquashTimer = Mathf.Max(0f, _landSquashTimer - dt);
            if (_shootRecoilTimer > 0f) _shootRecoilTimer = Mathf.Max(0f, _shootRecoilTimer - dt);

            if (isShooting)
            {
                _shootRepeatTimer -= dt;
                if (_shootRepeatTimer <= 0f)
                {
                    _shootRepeatTimer = 0.16f;
                    _shootRecoilTimer = 0.18f;
                    _pendingShootFx = true;
                }
            }
            else
            {
                _shootRepeatTimer = 0f;
            }

            _airBlend = Mathf.Lerp(_airBlend, isGrounded ? 0f : 1f, Mathf.Clamp01(dt * 14f));
            _jetpackBlend = Mathf.Lerp(_jetpackBlend, (!isGrounded && isJetpacking) ? 1f : 0f, Mathf.Clamp01(dt * 10f));
            _sprintBlend = Mathf.Lerp(_sprintBlend, (isGrounded && horizSpeed > 2.2f && (isSprinting || horizSpeed > 7.0f)) ? 1f : 0f, Mathf.Clamp01(dt * 10f));
            bool aimActive = isSucking || isHolding || isShooting || _shootRecoilTimer > 0.01f;
            _vacAimBlend = Mathf.Lerp(_vacAimBlend, aimActive ? 1f : 0f, Mathf.Clamp01(dt * 16f));
            _vacSuckBlend = Mathf.Lerp(_vacSuckBlend, isSucking ? 1f : 0f, Mathf.Clamp01(dt * 16f));
            _vacHoldBlend = Mathf.Lerp(_vacHoldBlend, isHolding ? 1f : 0f, Mathf.Clamp01(dt * 14f));

            // Drive native Vacpack Animator parameters if BeatrixOfficial exposes them
            for (int i = 0; i < _vacAnimators.Count; i++)
            {
                VacAnimatorBinding b = _vacAnimators[i];
                if (b.Anim == null) continue;
                if (b.HasActive) b.Anim.SetBool(AnimHashActive, aimActive);
                if (b.HasVacMode) b.Anim.SetBool(AnimHashVacMode, isSucking);
                if (b.HasHolding) b.Anim.SetBool(AnimHashHolding, isHolding);
                if (b.HasSprinting) b.Anim.SetBool(AnimHashSprinting, _sprintBlend > 0.5f);
            }

            // Drive interior Vacpack spiral color (_SpiralColor: 0=suck blue, 0.5=idle cyan, 1=shoot orange)
            float targetSpiral = isSucking ? 0.0f : ((isShooting || _shootRecoilTimer > 0.01f) ? 1.0f : 0.5f);
            if (_spiralColorVal > targetSpiral)
            {
                _spiralColorVal = Mathf.Max(targetSpiral, _spiralColorVal - dt * 3.5f);
            }
            else if (_spiralColorVal < targetSpiral)
            {
                _spiralColorVal = Mathf.Min(targetSpiral, _spiralColorVal + dt * 3.5f);
            }
            if (_vacColorPropBlock != null && _vacColorRenderers.Count > 0)
            {
                for (int i = 0; i < _vacColorRenderers.Count; i++)
                {
                    Renderer r = _vacColorRenderers[i];
                    if (r == null) continue;
                    r.GetPropertyBlock(_vacColorPropBlock);
                    _vacColorPropBlock.SetFloat(PropSpiralColor, _spiralColorVal);
                    r.SetPropertyBlock(_vacColorPropBlock);
                }
            }

            // Advance leg stride phase in the actual direction of travel (forward vs backward)
            float targetSign = 1f;
            if (_smoothLocalVel.z < -0.35f && Mathf.Abs(_smoothLocalVel.z) >= Mathf.Abs(_smoothLocalVel.x) * 0.5f)
            {
                targetSign = -1f;
            }
            _smoothForwardSign = Mathf.Lerp(_smoothForwardSign, targetSign, Mathf.Clamp01(dt * 10f));

            float groundWeight = Mathf.Clamp01(horizSpeed / 3.6f) * (1f - _airBlend * 0.85f);
            if (horizSpeed > 0.15f)
            {
                float cadence = 5.4f + horizSpeed * 1.40f;
                float phaseStep = dt * cadence * (Mathf.Abs(_smoothForwardSign) < 0.25f ? targetSign : Mathf.Sign(_smoothForwardSign));
                _walkPhase += phaseStep;
            }

            // Advance spiral intake spin
            if (_vacSuckBlend > 0.05f)
            {
                _vacSpiralAngle = (_vacSpiralAngle + dt * 920f * _vacSuckBlend) % 360f;
            }
            else if (_shootRecoilTimer > 0.01f)
            {
                _vacSpiralAngle = (_vacSpiralAngle - dt * 1100f) % 360f;
            }

            // Root bounce, landing squash, jump stretch, and dynamic body lean
            if (_modelRoot != null)
            {
                float bounce = Mathf.Abs(Mathf.Sin(_walkPhase)) * (0.045f + 0.045f * _sprintBlend) * groundWeight;
                float swayX = Mathf.Cos(_walkPhase) * 0.025f * groundWeight;
                float landProgress = 1f - (_landSquashTimer / 0.24f);
                float landEnv = _landSquashTimer > 0f ? Mathf.Sin(landProgress * Mathf.PI) : 0f;
                float landDip = -landEnv * 0.14f * _landImpactStrength;
                float takeoffEnv = _jumpTakeoffTimer > 0f ? (_jumpTakeoffTimer / 0.25f) : 0f;
                float jumpStretch = takeoffEnv * 0.04f;

                _modelRoot.localPosition = _modelBaseLocalPos + new Vector3(swayX, bounce + landDip + jumpStretch, 0f);

                float fwdRatio = horizSpeed > 0.25f ? Mathf.Clamp(_smoothLocalVel.z / horizSpeed, -0.7f, 1f) : 0f;
                float forwardLean = (5.0f + 7.5f * _sprintBlend) * groundWeight * fwdRatio;
                float airPitch = _airBlend * (Mathf.Clamp(-_smoothVelY * 1.1f, -8f, 9f) + _jetpackBlend * 7f);
                float landPitch = landEnv * 9f * _landImpactStrength;
                float strafeBank = horizSpeed > 0.4f ? (-_smoothLocalVel.x / Mathf.Max(horizSpeed, 5f)) * 3.5f * groundWeight : 0f;
                float bankRoll = Mathf.Clamp(strafeBank, -4f, 4f);

                _modelRoot.localRotation = Quaternion.Euler(forwardLean + airPitch + landPitch, 0f, bankRoll);
            }

            if (_nameTransform != null)
            {
                if (_cachedMainCam == null || !_cachedMainCam.isActiveAndEnabled)
                {
                    _cachedMainCam = Camera.main;
                }
                if (_cachedMainCam != null)
                {
                    Vector3 dir = _nameTransform.position - _cachedMainCam.transform.position;
                    if (dir.sqrMagnitude > 0.001f)
                    {
                        _nameTransform.rotation = Quaternion.LookRotation(dir);
                    }
                }
            }
        }

        private void LateUpdate()
        {
            if (!_usingOfficialModel || _officialInstance == null || _modelRoot == null) return;

            // Keep Beatrix centered horizontally between her feet (when standing) and hip sockets (when moving/airborne)
            // with a smooth blend so turning in place pivots around her stance without any snap.
            _officialInstance.localPosition = _instanceBaseLocalPos;
            if (_thighL != null && _thighR != null)
            {
                Vector3 mid = (_thighL.position + _thighR.position) * 0.5f;
                if (_footL != null && _footR != null)
                {
                    Vector3 midFeet = (_footL.position + _footR.position) * 0.5f;
                    float idleBlend = Mathf.Clamp01(1f - (_smoothLocalVel.magnitude / 0.8f)) * (1f - _airBlend);
                    mid = Vector3.Lerp(mid, midFeet, idleBlend);
                }
                Vector3 driftWorld = mid - _modelRoot.position;
                driftWorld.y = 0f;
                if (driftWorld.sqrMagnitude < 1.5f)
                {
                    _officialInstance.position -= driftWorld;
                }
            }

            // Layer procedural bone offsets AFTER Animator updates BeatrixIdle!
            Vector3 rightAxis = _modelRoot.right;
            Vector3 upAxis = _modelRoot.up;
            Vector3 fwdAxis = _modelRoot.forward;

            float horizSpeed = new Vector2(_smoothLocalVel.x, _smoothLocalVel.z).magnitude;
            float groundWeight = Mathf.Clamp01(horizSpeed / 3.6f) * (1f - _airBlend * 0.85f);
            float strafeRatio = horizSpeed > 0.25f ? Mathf.Clamp(_smoothLocalVel.x / horizSpeed, -1f, 1f) : 0f;
            float strafeWeight = Mathf.Abs(strafeRatio) * groundWeight;
            float sagittalScale = Mathf.Lerp(1f, 0.45f, Mathf.Abs(strafeRatio));

            float swingL = Mathf.Sin(_walkPhase);
            float swingR = Mathf.Sin(_walkPhase + Mathf.PI);
            float liftL = Mathf.Clamp01(Mathf.Cos(_walkPhase) * _smoothForwardSign);
            float liftR = Mathf.Clamp01(Mathf.Cos(_walkPhase + Mathf.PI) * _smoothForwardSign);

            float ascend = Mathf.Clamp01(_smoothVelY / 5.5f);
            float fall = Mathf.Clamp01(-_smoothVelY / 6.5f);
            float takeoffEnv = _jumpTakeoffTimer > 0f ? (_jumpTakeoffTimer / 0.25f) : 0f;
            float landProgress = 1f - (_landSquashTimer / 0.24f);
            float landEnv = _landSquashTimer > 0f ? Mathf.Sin(landProgress * Mathf.PI) * _landImpactStrength : 0f;
            float recoilProgress = 1f - (_shootRecoilTimer / 0.22f);
            float recoilEnv = _shootRecoilTimer > 0f ? Mathf.Sin(recoilProgress * Mathf.PI) : 0f;

            // 1. Pelvis (MainHipJ) twist, roll, and landing/jump tilt
            if (_pelvis != null)
            {
                float hipTwist = Mathf.Cos(_walkPhase) * (6.5f + 4.5f * _sprintBlend) * groundWeight;
                float hipRoll = Mathf.Sin(_walkPhase) * 3.5f * groundWeight;
                float hipPitch = (landEnv * 10f) - ((ascend + takeoffEnv * 0.5f) * 7f * _airBlend);
                RotateBoneWorld(_pelvis, rightAxis, hipPitch);
                RotateBoneWorld(_pelvis, upAxis, hipTwist);
                RotateBoneWorld(_pelvis, fwdAxis, hipRoll);
            }

            // 2. Spine & Chest counter-twist, sprint lean, jump posture, and vac brace
            if (_spine != null)
            {
                float spineTwist = -Mathf.Cos(_walkPhase) * (6.0f + 4.0f * _sprintBlend) * groundWeight;
                float aimTwist = -8f * _vacAimBlend;
                float fwdRatio = horizSpeed > 0.25f ? Mathf.Clamp(_smoothLocalVel.z / horizSpeed, -0.5f, 1f) : 0f;
                float spineLean = (4.0f + 6.5f * _sprintBlend) * groundWeight * fwdRatio
                    + (landEnv * 12f)
                    + ((-ascend * 8f + fall * 10f + _jetpackBlend * 8f) * _airBlend);
                RotateBoneWorld(_spine, rightAxis, spineLean);
                RotateBoneWorld(_spine, upAxis, spineTwist + aimTwist);
            }
            if (_chest != null)
            {
                float chestTwist = -Mathf.Cos(_walkPhase) * (3.5f + 2.5f * _sprintBlend) * groundWeight;
                RotateBoneWorld(_chest, upAxis, chestTwist);
            }

            // 3. Neck & Head follow vertical look pitch cleanly
            float clampedPitch = Mathf.Clamp(_smoothPitch, -55f, 55f);
            if (_neck != null)
            {
                RotateBoneWorld(_neck, rightAxis, clampedPitch * 0.42f);
            }
            if (_head != null)
            {
                RotateBoneWorld(_head, rightAxis, clampedPitch * 0.58f);
            }
            else if (_neck == null && _spine != null)
            {
                RotateBoneWorld(_spine, rightAxis, clampedPitch * 0.35f);
            }

            // 4. Legs: Direction-aware stride + swing knee-lift + strafe abduction + jump/fall/jetpack + landing squash
            float maxThighDeg = (36f + 16f * _sprintBlend) * sagittalScale;
            float maxKneeSwing = (48f + 22f * _sprintBlend) * sagittalScale;
            float pushKnee = 16f + 12f * _sprintBlend;

            // Left Leg
            float thighSagittalL = (-swingL * maxThighDeg * groundWeight)
                + ((-46f * ascend - 28f * fall - 22f * _jetpackBlend) * _airBlend)
                + (-24f * landEnv);
            float thighLateralL = (swingL * 15f * strafeWeight) + (-5f * _airBlend);
            float kneeBendL = ((liftL * maxKneeSwing + Mathf.Max(0f, -swingL) * pushKnee) * groundWeight)
                + ((76f * ascend + 50f * fall + 46f * _jetpackBlend + Mathf.Sin(Time.time * 10f) * 6f * _jetpackBlend) * _airBlend)
                + (46f * landEnv);
            float footAngleL = ((-liftL * 14f + Mathf.Max(0f, -swingL) * 22f) * groundWeight)
                + ((22f * ascend - 10f * fall + 16f * _jetpackBlend) * _airBlend)
                + (-20f * landEnv);
            float toeAngleL = Mathf.Max(0f, -swingL) * 24f * groundWeight;

            if (_thighL != null)
            {
                RotateBoneWorld(_thighL, rightAxis, thighSagittalL);
                RotateBoneWorld(_thighL, fwdAxis, thighLateralL);
            }
            if (_calfL != null) RotateBoneWorld(_calfL, rightAxis, kneeBendL);
            if (_footL != null) RotateBoneWorld(_footL, rightAxis, footAngleL);
            if (_toeL != null) RotateBoneWorld(_toeL, rightAxis, toeAngleL);

            // Right Leg
            float thighSagittalR = (-swingR * maxThighDeg * groundWeight)
                + ((-10f * ascend - 18f * fall - 24f * _jetpackBlend) * _airBlend)
                + (-24f * landEnv);
            float thighLateralR = (-swingL * 15f * strafeWeight) + (5f * _airBlend);
            float kneeBendR = ((liftR * maxKneeSwing + Mathf.Max(0f, -swingR) * pushKnee) * groundWeight)
                + ((34f * ascend + 40f * fall + 50f * _jetpackBlend - Mathf.Sin(Time.time * 10f) * 6f * _jetpackBlend) * _airBlend)
                + (46f * landEnv);
            float footAngleR = ((-liftR * 14f + Mathf.Max(0f, -swingR) * 22f) * groundWeight)
                + ((26f * ascend - 8f * fall + 16f * _jetpackBlend) * _airBlend)
                + (-20f * landEnv);
            float toeAngleR = Mathf.Max(0f, -swingR) * 24f * groundWeight;

            if (_thighR != null)
            {
                RotateBoneWorld(_thighR, rightAxis, thighSagittalR);
                RotateBoneWorld(_thighR, fwdAxis, thighLateralR);
            }
            if (_calfR != null) RotateBoneWorld(_calfR, rightAxis, kneeBendR);
            if (_footR != null) RotateBoneWorld(_footR, rightAxis, footAngleR);
            if (_toeR != null) RotateBoneWorld(_toeR, rightAxis, toeAngleR);

            // 5. Left Arm (clean geometric posing for idle/walk/sprint/jump/vac-brace)
            float nonVacWeight = 1f - _vacAimBlend;
            float sprintArmWeight = _sprintBlend * nonVacWeight;
            float airNonVacWeight = _airBlend * nonVacWeight;
            float idleWalkArmWeight = Mathf.Max(0f, 1f - sprintArmWeight - airNonVacWeight - _vacAimBlend);

            if (_clavicleL != null && _upperArmL != null)
            {
                Vector3 desiredClavL = (-rightAxis * 0.94f + upAxis * (0.16f + 0.14f * ascend * _airBlend) + fwdAxis * 0.08f).normalized;
                RotateTowardDir(_clavicleL, _upperArmL.position - _clavicleL.position, desiredClavL, 0.85f, fwdAxis);
            }
            if (_upperArmL != null && _forearmL != null)
            {
                Vector3 idleWalkUpperL = (-upAxis * 0.92f + fwdAxis * (-swingR * 0.36f * groundWeight) - rightAxis * 0.24f).normalized;
                Vector3 sprintUpperL = (-upAxis * 0.72f + fwdAxis * (-swingR * 0.55f) - rightAxis * 0.22f).normalized;
                Vector3 airUpperL = (-upAxis * 0.42f + fwdAxis * (0.45f * ascend) - rightAxis * 0.72f).normalized;
                Vector3 vacUpperL = (-upAxis * 0.78f + fwdAxis * 0.46f - rightAxis * 0.16f).normalized;

                Vector3 desiredUpperL = (idleWalkUpperL * idleWalkArmWeight
                    + sprintUpperL * sprintArmWeight
                    + airUpperL * airNonVacWeight
                    + vacUpperL * _vacAimBlend);
                RotateTowardDir(_upperArmL, _forearmL.position - _upperArmL.position, desiredUpperL, 1.0f, rightAxis);

                if (_wristL != null)
                {
                    Vector3 idleWalkForeL = (-upAxis * 0.75f + fwdAxis * (0.55f - swingR * 0.25f * groundWeight) - rightAxis * 0.14f).normalized;
                    Vector3 sprintForeL = (fwdAxis * (0.85f - swingR * 0.15f) + upAxis * 0.35f + rightAxis * 0.15f).normalized;
                    Vector3 airForeL = (fwdAxis * 0.55f + upAxis * (0.40f * ascend) - rightAxis * 0.55f).normalized;
                    Vector3 vacForeL = (fwdAxis * 0.82f + upAxis * 0.22f + rightAxis * 0.28f).normalized;

                    Vector3 desiredForeL = (idleWalkForeL * idleWalkArmWeight
                        + sprintForeL * sprintArmWeight
                        + airForeL * airNonVacWeight
                        + vacForeL * _vacAimBlend);
                    RotateTowardDir(_forearmL, _wristL.position - _forearmL.position, desiredForeL, 1.0f, rightAxis);
                }
            }

            // 6. Right Arm & Vacpack (cleanly clear of torso/hip, matching 1st-person WeaponVacuum + vp_FPWeapon!)
            Vector3 aimWorldDir = Quaternion.AngleAxis(clampedPitch - recoilEnv * 11f, rightAxis) * fwdAxis;

            if (_clavicleR != null && _upperArmR != null)
            {
                Vector3 desiredClavR = (rightAxis * 0.94f + upAxis * (0.12f + 0.10f * _vacAimBlend) + fwdAxis * (0.10f + 0.12f * _vacAimBlend)).normalized;
                RotateTowardDir(_clavicleR, _upperArmR.position - _clavicleR.position, desiredClavR, 1.0f, fwdAxis);
            }
            if (_upperArmR != null && _forearmR != null)
            {
                Vector3 idleWalkUpperR = (-upAxis * 0.88f + fwdAxis * (0.26f - swingL * 0.16f * groundWeight) + rightAxis * 0.40f).normalized;
                Vector3 sprintUpperR = (-upAxis * 0.72f + fwdAxis * (0.54f + Mathf.Sin(_walkPhase) * 0.16f) + rightAxis * 0.30f).normalized;
                Vector3 airUpperR = (-upAxis * 0.62f + fwdAxis * 0.40f + rightAxis * 0.56f).normalized;
                Vector3 vacUpperR = (-upAxis * 0.48f + aimWorldDir * 0.84f + rightAxis * 0.24f).normalized;

                Vector3 desiredUpperR = (idleWalkUpperR * idleWalkArmWeight
                    + sprintUpperR * sprintArmWeight
                    + airUpperR * airNonVacWeight
                    + vacUpperR * _vacAimBlend);
                RotateTowardDir(_upperArmR, _forearmR.position - _upperArmR.position, desiredUpperR, 1.0f, rightAxis);

                if (_wristR != null)
                {
                    Vector3 idleWalkForeR = (fwdAxis * 0.94f + rightAxis * 0.20f - upAxis * 0.24f).normalized;
                    Vector3 sprintForeR = (fwdAxis * 0.86f - rightAxis * 0.34f + upAxis * 0.04f).normalized;
                    Vector3 airForeR = (fwdAxis * 0.88f + rightAxis * 0.16f + upAxis * (0.12f * ascend - 0.14f * fall)).normalized;
                    Vector3 vacForeR = (aimWorldDir * 0.96f + rightAxis * 0.04f + upAxis * 0.02f).normalized;

                    Vector3 desiredForeR = (idleWalkForeR * idleWalkArmWeight
                        + sprintForeR * sprintArmWeight
                        + airForeR * airNonVacWeight
                        + vacForeR * _vacAimBlend);
                    RotateTowardDir(_forearmR, _wristR.position - _forearmR.position, desiredForeR, 1.0f, rightAxis);
                }
            }

            // 7. Align wrist + Vacpack cleanly outside Beatrix's right hip/side and match 1st-person roll
            Vector3 desiredBarrelDir = fwdAxis;
            if (_wristR != null && _vacBone != null && _vacBarrelBone != null)
            {
                Vector3 idleWalkBarrel = (fwdAxis * 0.98f + rightAxis * 0.06f - upAxis * 0.12f).normalized;
                Vector3 sprintBarrel = (fwdAxis * 0.88f - rightAxis * 0.36f + upAxis * 0.06f).normalized;
                Vector3 airBarrel = (fwdAxis * 0.94f + rightAxis * 0.06f + upAxis * (0.10f * ascend - 0.12f * fall)).normalized;
                Vector3 vacAimBarrel = (aimWorldDir * 0.99f - rightAxis * 0.04f).normalized;

                desiredBarrelDir = (idleWalkBarrel * idleWalkArmWeight
                    + sprintBarrel * sprintArmWeight
                    + airBarrel * airNonVacWeight
                    + vacAimBarrel * _vacAimBlend).normalized;

                Vector3 currBarrel = _vacBarrelBone.position - _vacBone.position;
                if (currBarrel.sqrMagnitude > 0.0001f)
                {
                    if (Vector3.Dot(currBarrel.normalized, desiredBarrelDir) < -0.55f)
                    {
                        RotateBoneWorld(_wristR, rightAxis, -110f);
                        currBarrel = _vacBarrelBone.position - _vacBone.position;
                    }
                    RotateTowardDir(_wristR, currBarrel, desiredBarrelDir, 1.0f, rightAxis);

                    // Match 1st-person Vacpack orientation: spiral window on inner-left, orange arch on top-right
                    if (_vacHandleBone != null)
                    {
                        Vector3 currHandleProj = Vector3.ProjectOnPlane(_vacHandleBone.position - _vacBone.position, desiredBarrelDir);
                        Vector3 desiredHandleUp = Vector3.ProjectOnPlane(-rightAxis * 0.88f + upAxis * 0.48f, desiredBarrelDir);
                        if (currHandleProj.sqrMagnitude > 0.0001f && desiredHandleUp.sqrMagnitude > 0.0001f)
                        {
                            float rollErr = Vector3.SignedAngle(currHandleProj.normalized, desiredHandleUp.normalized, desiredBarrelDir);
                            RotateBoneWorld(_wristR, desiredBarrelDir, rollErr);
                        }
                    }
                }
            }

            // 8. Vacpack secondary motion (subtle walk sway, suction rumble, shoot recoil, spiral spin)
            if (_vacBone != null)
            {
                float vacWalkRoll = Mathf.Cos(_walkPhase) * 2.2f * groundWeight;
                float vacSuckRumbleX = Mathf.Sin(Time.time * 52f) * 1.4f * _vacSuckBlend;
                float vacSuckRumbleY = Mathf.Cos(Time.time * 63f) * 1.0f * _vacSuckBlend;
                float vacHoldSway = Mathf.Sin(Time.time * 12f) * 0.8f * _vacHoldBlend;
                float vacRecoilPitch = -10f * recoilEnv;

                RotateBoneWorld(_vacBone, rightAxis, vacSuckRumbleX + vacHoldSway + vacRecoilPitch);
                RotateBoneWorld(_vacBone, upAxis, vacSuckRumbleY);
                RotateBoneWorld(_vacBone, fwdAxis, vacWalkRoll);
            }

            if (_vacBarrelBone != null)
            {
                float scalePulse = 1f + 0.16f * recoilEnv + 0.04f * Mathf.Sin(Time.time * 36f) * _vacSuckBlend;
                _vacBarrelBone.localScale = _vacBarrelBaseScale * scalePulse;
            }

            if (_vacSpiralBone != null && Mathf.Abs(_vacSpiralAngle) > 0.01f)
            {
                Vector3 barrelAxis = desiredBarrelDir;
                if (_vacBarrelBone != null && _vacBone != null)
                {
                    Vector3 diff = _vacBarrelBone.position - _vacBone.position;
                    if (diff.sqrMagnitude > 0.0001f)
                    {
                        barrelAxis = diff.normalized;
                    }
                }
                RotateBoneWorld(_vacSpiralBone, barrelAxis, _vacSpiralAngle);
            }

            if (_vacTriggerBone != null && (_vacSuckBlend > 0.05f || recoilEnv > 0.05f))
            {
                float triggerPull = (18f * _vacSuckBlend) + (22f * recoilEnv);
                RotateBoneWorld(_vacTriggerBone, rightAxis, triggerPull);
            }

            // 9. Official Slime Rancher suction air vortex (vacFX) & shoot burst (shootFX)
            Vector3 nozzlePos = _vacBarrelBone != null ? _vacBarrelBone.position : (_modelRoot.position + fwdAxis * 0.55f + upAxis * 1.15f);
            Vector3 nozzleDir = (_vacBarrelBone != null && _vacBone != null && (_vacBarrelBone.position - _vacBone.position).sqrMagnitude > 0.0001f)
                ? (_vacBarrelBone.position - _vacBone.position).normalized
                : desiredBarrelDir;

            if (_vacFxObj != null)
            {
                bool isSucking = (_animFlags & FlagVacSuck) != 0;
                bool isHolding = (_animFlags & FlagVacHolding) != 0;
                bool showVacFx = isSucking && !isHolding;

                if (showVacFx)
                {
                    Vector3 fxUp = Vector3.ProjectOnPlane(upAxis, nozzleDir);
                    if (fxUp.sqrMagnitude < 0.0001f) fxUp = fwdAxis;
                    _vacFxObj.transform.position = nozzlePos + nozzleDir * 0.20f;
                    _vacFxObj.transform.rotation = Quaternion.LookRotation(nozzleDir, fxUp.normalized) * _vacFxBaseLocalRot;
                }

                if (_vacFxObj.activeSelf != showVacFx)
                {
                    _vacFxObj.SetActive(showVacFx);
                }
            }

            if (_pendingShootFx)
            {
                _pendingShootFx = false;
                if (_cachedShootFxPrefab != null)
                {
                    try
                    {
                        GameObject sfx = Instantiate(_cachedShootFxPrefab, nozzlePos + nozzleDir * 0.18f, Quaternion.LookRotation(nozzleDir, upAxis));
                        SetLayerRecursively(sfx, 0);
                        sfx.SetActive(true);
                        Destroy(sfx, 1.5f);
                    }
                    catch { }
                }
            }
        }

        private static void RotateTowardDir(Transform bone, Vector3 currentWorldDir, Vector3 targetWorldDir, float weight, Vector3 fallbackAxis)
        {
            if (bone == null || weight <= 0.001f) return;
            if (currentWorldDir.sqrMagnitude < 0.0001f || targetWorldDir.sqrMagnitude < 0.0001f) return;

            Vector3 curr = currentWorldDir.normalized;
            Vector3 targ = targetWorldDir.normalized;
            float dot = Vector3.Dot(curr, targ);

            Quaternion delta;
            if (dot < -0.96f && fallbackAxis.sqrMagnitude > 0.0001f)
            {
                delta = Quaternion.AngleAxis(180f, fallbackAxis.normalized);
            }
            else
            {
                delta = Quaternion.FromToRotation(curr, targ);
            }

            if (weight < 0.999f)
            {
                delta = Quaternion.Slerp(Quaternion.identity, delta, Mathf.Clamp01(weight));
            }
            bone.rotation = delta * bone.rotation;
        }

        private static void RotateBoneWorld(Transform bone, Vector3 worldAxis, float degrees)
        {
            if (Mathf.Abs(degrees) < 0.05f) return;
            bone.rotation = Quaternion.AngleAxis(degrees, worldAxis) * bone.rotation;
        }
    }
}
