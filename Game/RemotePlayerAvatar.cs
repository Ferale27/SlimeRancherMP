using System;
using System.Collections.Generic;
using UnityEngine;

namespace SlimeRancherMP.Game
{
    /// <summary>
    /// Visual representation of a remote rancher using Beatrix's official 3D model
    /// with camera/layer/bounds cleanup, zero leftover primitive blocks, and
    /// LateUpdate procedural Bip001 bone animations layered on top of BeatrixIdle.
    /// </summary>
    public sealed class RemotePlayerAvatar : MonoBehaviour
    {
        public int PlayerId { get; private set; }
        public string PlayerName { get; private set; }

        private Vector3 _targetPos;
        private float _targetYaw;
        private float _targetPitch;
        private bool _vacActive;
        private bool _hasSnapshot;

        private Transform _modelRoot;
        private Transform _officialInstance;
        private GameObject _fallbackRoot;
        private GameObject _vacBeamObj;
        private Transform _vacBeamAnchor;
        private bool _usingOfficialModel;
        private float _nextModelRetryTime;

        private Vector3 _modelBaseLocalPos;
        private Quaternion _modelBaseLocalRot = Quaternion.identity;

        // Motion state for smooth procedural animation
        private float _walkPhase;
        private float _smoothSpeed;
        private float _smoothVelY;
        private float _smoothTurnRate;
        private float _prevYaw;

        // Discovered skeleton bones on Beatrix (*J rig with Bip001 fallback)
        private Transform _pelvis;
        private Transform _spine;
        private Transform _chest;
        private Transform _neck;
        private Transform _head;
        private Transform _upperArmL;
        private Transform _forearmL;
        private Transform _upperArmR;
        private Transform _forearmR;
        private Transform _thighL;
        private Transform _calfL;
        private Transform _footL;
        private Transform _thighR;
        private Transform _calfR;
        private Transform _footR;
        private Transform _vacBarrelBone;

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
            _hasSnapshot = false;

            GameObject modelRootObj = new GameObject("ModelRoot");
            modelRootObj.transform.SetParent(transform, false);
            _modelRoot = modelRootObj.transform;
            _modelBaseLocalPos = Vector3.zero;
            _modelBaseLocalRot = Quaternion.identity;

            if (!TryBuildOfficialBeatrix())
            {
                BuildFallbackModel();
            }

            CreateVacBeamEffect();

            // Floating nameplate above head
            GameObject labelObj = new GameObject("Nameplate");
            labelObj.transform.SetParent(transform, false);
            labelObj.transform.localPosition = new Vector3(0f, 2.15f, 0f);
            _nameTransform = labelObj.transform;

            _nameText = labelObj.AddComponent<TextMesh>();
            _nameText.text = PlayerName;
            _nameText.alignment = TextAlignment.Center;
            _nameText.anchor = TextAnchor.MiddleCenter;
            _nameText.characterSize = 0.075f;
            _nameText.fontSize = 36;
            _nameText.color = Color.white;
        }

        private void CreateVacBeamEffect()
        {
            GameObject beam = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            beam.name = "VacSuctionBeam";
            Collider col = beam.GetComponent<Collider>();
            if (col != null) Destroy(col);

            Transform anchor = _vacBarrelBone != null ? _vacBarrelBone : (_upperArmR != null ? _upperArmR : _modelRoot);
            _vacBeamAnchor = anchor;
            beam.transform.SetParent(_modelRoot, false);
            beam.transform.localPosition = new Vector3(0.28f, 1.05f, 0.95f);
            beam.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            beam.transform.localScale = new Vector3(0.18f, 0.55f, 0.18f);

            Renderer rend = beam.GetComponent<Renderer>();
            if (rend != null)
            {
                Shader shader = Shader.Find("Particles/Alpha Blended");
                if (shader == null) shader = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
                if (shader == null) shader = Shader.Find("Sprites/Default");
                if (shader != null)
                {
                    Material mat = new Material(shader);
                    mat.color = new Color(0.30f, 0.90f, 1.0f, 0.35f);
                    rend.material = mat;
                }
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }

            beam.SetActive(false);
            _vacBeamObj = beam;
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
                    Bounds rawBounds = ComputeCombinedBounds(rawRends);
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

                // Ensure Animator keeps animating even when slightly off-center
                Animator[] animators = instance.GetComponentsInChildren<Animator>(true);
                for (int i = 0; i < animators.Length; i++)
                {
                    animators[i].cullingMode = AnimatorCullingMode.AlwaysAnimate;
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

                Bounds b = ComputeCombinedBounds(rends);
                float height = Mathf.Max(0.1f, b.size.y);
                float targetHeight = 1.72f;
                float scaleFactor = targetHeight / height;
                if (scaleFactor < 0.05f || scaleFactor > 20f) scaleFactor = 1f;

                instance.transform.localScale = Vector3.one * scaleFactor;
                b = ComputeCombinedBounds(rends);

                Vector3 offsetWorld = _modelRoot.position - new Vector3(b.center.x, b.min.y, b.center.z);
                instance.transform.position += offsetWorld;
                _officialInstance = instance.transform;

                DiscoverBones(instance);

                if (_fallbackRoot != null)
                {
                    Destroy(_fallbackRoot);
                    _fallbackRoot = null;
                }

                _usingOfficialModel = true;
                Plugin.Log.LogInfo(string.Format(
                    "[SRMP] Modelo oficial de Beatrix cargado para jugador #{0} (escala={1:0.00}, renderers={2}).",
                    PlayerId, scaleFactor, rends.Length));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] No se pudo instanciar Beatrix oficial: " + ex.Message);
                return false;
            }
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
                if (_pelvis == null && (low == "pelvisj" || low.Contains("pelvis"))) _pelvis = t;
                else if (_spine == null && (low == "spine01j" || low == "bip001 spine" || low.EndsWith("spine"))) _spine = t;
                else if (_chest == null && (low == "spine03j" || low == "spine02j" || low.Contains("spine1") || low.Contains("chest"))) _chest = t;
                else if (_neck == null && (low == "neckj" || low.Contains("neck"))) _neck = t;
                else if (_head == null && (low == "headj" || (low.Contains("head") && !low.Contains("mesh") && !low.Contains("tip")))) _head = t;
                else if (_upperArmL == null && (low == "lshoulderj" || low.Contains("l upperarm"))) _upperArmL = t;
                else if (_forearmL == null && (low == "lelbowj" || low == "lforearmj" || low.Contains("l forearm"))) _forearmL = t;
                else if (_upperArmR == null && (low == "rshoulderj" || low.Contains("r upperarm"))) _upperArmR = t;
                else if (_forearmR == null && (low == "relbowj" || low == "rforearmj" || low.Contains("r forearm"))) _forearmR = t;
                else if (_thighL == null && (low == "lhipj" || low.Contains("l thigh") || low.Contains("l upleg"))) _thighL = t;
                else if (_calfL == null && (low == "lkneej" || low.Contains("l calf") || low.Contains("l shin"))) _calfL = t;
                else if (_footL == null && (low == "lanklej" || low.Contains("l foot"))) _footL = t;
                else if (_thighR == null && (low == "rhipj" || low.Contains("r thigh") || low.Contains("r upleg"))) _thighR = t;
                else if (_calfR == null && (low == "rkneej" || low.Contains("r calf") || low.Contains("r shin"))) _calfR = t;
                else if (_footR == null && (low == "ranklej" || low.Contains("r foot"))) _footR = t;
                else if (_vacBarrelBone == null && low.Contains("bone_barrel")) _vacBarrelBone = t;
            }

            if (!_loggedBonesOnce)
            {
                _loggedBonesOnce = true;
                Plugin.Log.LogInfo("[SRMP] Huesos Beatrix detectados (" + foundNames.Count + "): " + string.Join(", ", foundNames.ToArray()));
                Plugin.Log.LogInfo(string.Format(
                    "[SRMP] Rig asignado -> Spine={0}, ArmL={1}/{2}, ArmR={3}/{4}, LegL={5}/{6}/{7}, LegR={8}/{9}/{10}",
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
                    _footR != null ? _footR.name : "null"));
            }
        }

        private static GameObject FindBeatrixPrefab()
        {
            if (_cachedBeatrixPrefab != null) return _cachedBeatrixPrefab;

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
                new Vector3(0f, 0.9f, 0f), new Vector3(0.65f, 0.85f, 0.65f), suitColor);
            CreatePrimitivePart("Head", PrimitiveType.Sphere, _fallbackRoot.transform,
                new Vector3(0f, 1.68f, 0f), new Vector3(0.46f, 0.46f, 0.46f), skinColor);

            _usingOfficialModel = false;
        }

        private static Bounds ComputeCombinedBounds(Renderer[] rends)
        {
            Bounds combined = rends[0].bounds;
            for (int i = 1; i < rends.Length; i++)
            {
                if (rends[i] != null) combined.Encapsulate(rends[i].bounds);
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

        private static GameObject CreatePrimitivePart(string name, PrimitiveType primitive, Transform parent, Vector3 localPos, Vector3 localScale, Color color)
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
                    rend.material = mat;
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
            _targetPos = pos;
            _targetYaw = yaw;
            _targetPitch = pitch;
            _vacActive = vacActive;

            if (!_hasSnapshot)
            {
                transform.position = pos;
                transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                _prevYaw = yaw;
                _hasSnapshot = true;
            }

            if (_vacBeamObj != null && _vacBeamObj.activeSelf != _vacActive)
            {
                _vacBeamObj.SetActive(_vacActive);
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

            float dt = Time.deltaTime;
            if (dt <= 0.00001f) return;

            float lerpFactor = Mathf.Clamp01(dt * 15f);
            Vector3 prevPos = transform.position;

            if (Vector3.Distance(prevPos, _targetPos) > 15f)
            {
                transform.position = _targetPos;
            }
            else
            {
                transform.position = Vector3.Lerp(prevPos, _targetPos, lerpFactor);
            }

            Quaternion targetRot = Quaternion.Euler(0f, _targetYaw, 0f);
            transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, lerpFactor);

            // Compute smooth horizontal speed, vertical speed, and turn rate
            Vector3 delta = transform.position - prevPos;
            float instHorizSpeed = new Vector2(delta.x, delta.z).magnitude / dt;
            float instVelY = delta.y / dt;
            float currentYaw = transform.eulerAngles.y;
            float deltaYaw = Mathf.DeltaAngle(_prevYaw, currentYaw) / dt;
            _prevYaw = currentYaw;

            _smoothSpeed = Mathf.Lerp(_smoothSpeed, Mathf.Min(instHorizSpeed, 14f), Mathf.Clamp01(dt * 10f));
            _smoothVelY = Mathf.Lerp(_smoothVelY, Mathf.Clamp(instVelY, -15f, 15f), Mathf.Clamp01(dt * 10f));
            _smoothTurnRate = Mathf.Lerp(_smoothTurnRate, Mathf.Clamp(deltaYaw, -240f, 240f), Mathf.Clamp01(dt * 8f));

            float walkWeight = Mathf.Clamp01(_smoothSpeed / 4.2f);
            if (walkWeight > 0.03f)
            {
                _walkPhase += dt * (5.0f + _smoothSpeed * 1.55f);
            }

            // Body root subtle lean, turn bank, and stride bounce
            if (_modelRoot != null)
            {
                float bounce = Mathf.Abs(Mathf.Sin(_walkPhase)) * 0.06f * walkWeight;
                float swayX = Mathf.Cos(_walkPhase) * 0.025f * walkWeight;
                _modelRoot.localPosition = _modelBaseLocalPos + new Vector3(swayX, bounce, 0f);

                float forwardLean = walkWeight * 8.5f;
                float bankRoll = Mathf.Clamp(-_smoothTurnRate * 0.045f, -10f, 10f);
                _modelRoot.localRotation = Quaternion.Euler(forwardLean, 0f, bankRoll);
            }

            // Update suction beam position/aim
            if (_vacBeamObj != null && _vacBeamObj.activeSelf)
            {
                if (_vacBarrelBone != null)
                {
                    _vacBeamObj.transform.position = _vacBarrelBone.position + transform.forward * 0.65f;
                    _vacBeamObj.transform.rotation = Quaternion.LookRotation(Quaternion.Euler(_targetPitch, currentYaw, 0f) * Vector3.forward) * Quaternion.Euler(90f, 0f, 0f);
                }
                else
                {
                    Quaternion aimRot = Quaternion.Euler(_targetPitch, 0f, 0f);
                    _vacBeamObj.transform.localPosition = new Vector3(0.24f, 1.02f, 0.25f) + (aimRot * (Vector3.forward * 0.72f));
                    _vacBeamObj.transform.localRotation = aimRot * Quaternion.Euler(90f, 0f, 0f);
                }
                float pulse = 0.16f + 0.05f * Mathf.Sin(Time.time * 20f);
                _vacBeamObj.transform.localScale = new Vector3(pulse, 0.55f, pulse);
            }

            if (_nameTransform != null && Camera.main != null)
            {
                Vector3 dir = _nameTransform.position - Camera.main.transform.position;
                if (dir.sqrMagnitude > 0.001f)
                {
                    _nameTransform.rotation = Quaternion.LookRotation(dir);
                }
            }
        }

        private void LateUpdate()
        {
            if (!_usingOfficialModel || _officialInstance == null || _modelRoot == null) return;

            // Layer procedural bone offsets AFTER Animator updates BeatrixIdle!
            Vector3 rightAxis = _modelRoot.right;
            Vector3 upAxis = _modelRoot.up;
            Vector3 fwdAxis = _modelRoot.forward;

            float walkWeight = Mathf.Clamp01(_smoothSpeed / 4.2f);
            float airWeight = Mathf.Clamp01((Mathf.Abs(_smoothVelY) - 0.8f) / 3.5f);
            float swing = Mathf.Sin(_walkPhase);
            float swingOpp = Mathf.Sin(_walkPhase + Mathf.PI);

            // Spine / Chest natural twist & breathing tilt
            if (_spine != null)
            {
                float twist = Mathf.Cos(_walkPhase) * 6.5f * walkWeight;
                float lean = walkWeight * 5.0f;
                RotateBoneWorld(_spine, rightAxis, lean);
                RotateBoneWorld(_spine, upAxis, twist);
            }
            if (_chest != null)
            {
                float chestTwist = Mathf.Cos(_walkPhase) * 4.5f * walkWeight;
                RotateBoneWorld(_chest, upAxis, chestTwist);
            }

            // Head / Neck follow remote player's vertical look pitch (+ subtle walk counter-stabilization)
            float clampedPitch = Mathf.Clamp(_targetPitch, -55f, 55f);
            if (_neck != null)
            {
                RotateBoneWorld(_neck, rightAxis, clampedPitch * 0.45f);
            }
            if (_head != null)
            {
                RotateBoneWorld(_head, rightAxis, clampedPitch * 0.55f);
            }
            else if (_neck == null && _spine != null)
            {
                RotateBoneWorld(_spine, rightAxis, clampedPitch * 0.35f);
            }

            // Legs stride, knee bend & foot/ankle articulation
            // Note: Unity AngleAxis(+deg, rightAxis) rotates -up toward -forward (backward),
            // so negative angle swings a hanging limb forward and positive bends knees backward.
            if (_thighL != null)
            {
                float thighAngleL = (-swing * 36f * walkWeight) - (airWeight * 24f);
                RotateBoneWorld(_thighL, rightAxis, thighAngleL);
            }
            if (_calfL != null)
            {
                float kneeL = (Mathf.Max(0f, -swing) * 42f * walkWeight) + (airWeight * 38f);
                RotateBoneWorld(_calfL, rightAxis, kneeL);
            }
            if (_footL != null)
            {
                float footL = (-swing * 16f * walkWeight) + (airWeight * 18f);
                RotateBoneWorld(_footL, rightAxis, footL);
            }

            if (_thighR != null)
            {
                float thighAngleR = (-swingOpp * 36f * walkWeight) - (airWeight * 14f);
                RotateBoneWorld(_thighR, rightAxis, thighAngleR);
            }
            if (_calfR != null)
            {
                float kneeR = (Mathf.Max(0f, -swingOpp) * 42f * walkWeight) + (airWeight * 24f);
                RotateBoneWorld(_calfR, rightAxis, kneeR);
            }
            if (_footR != null)
            {
                float footR = (-swingOpp * 16f * walkWeight) + (airWeight * 12f);
                RotateBoneWorld(_footR, rightAxis, footR);
            }

            // Arms swing in opposition to legs; right arm raises to aim vacpack when active
            if (_upperArmL != null)
            {
                float armAngleL = (-swingOpp * 28f * walkWeight) + (airWeight * -20f);
                RotateBoneWorld(_upperArmL, rightAxis, armAngleL);
            }
            if (_forearmL != null)
            {
                float forearmAngleL = (-16f * walkWeight) + (Mathf.Max(0f, swingOpp) * -16f * walkWeight);
                RotateBoneWorld(_forearmL, rightAxis, forearmAngleL);
            }

            if (_upperArmR != null)
            {
                float vacAimBias = _vacActive ? (-26f + clampedPitch * 0.55f) : (-swing * 22f * walkWeight);
                RotateBoneWorld(_upperArmR, rightAxis, vacAimBias);
                if (_vacActive)
                {
                    RotateBoneWorld(_upperArmR, fwdAxis, -6f);
                }
            }
            if (_forearmR != null)
            {
                float forearmAngleR = _vacActive ? -18f : (-14f * walkWeight);
                RotateBoneWorld(_forearmR, rightAxis, forearmAngleR);
            }
        }

        private static void RotateBoneWorld(Transform bone, Vector3 worldAxis, float degrees)
        {
            if (Mathf.Abs(degrees) < 0.05f) return;
            bone.rotation = Quaternion.AngleAxis(degrees, worldAxis) * bone.rotation;
        }
    }
}
