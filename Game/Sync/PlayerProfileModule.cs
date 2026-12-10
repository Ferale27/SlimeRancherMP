using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using SlimeRancherMP.Core;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game.Sync
{
    /// <summary>
    /// Separates per-player Vacpack inventory, upgrades, and position keyed by PlayerUUID
    /// from the shared world SavedGame, so new players spawn cleanly at the Ranch House
    /// with an empty Vacpack and reconnecting players preserve personal gear.
    /// </summary>
    public sealed class PlayerProfileModule
    {
        private static readonly MethodInfo CheckAllUpgradeLockersMethod =
            AccessTools.Method(typeof(PlayerState), "CheckAllUpgradeLockers");

        public sealed class PlayerProfileData
        {
            public string PlayerUuid;
            public string InstanceId;
            public Vector3 Position;
            public int[] SlotIds;
            public int[] SlotCounts;
            public List<PlayerState.Upgrade> Upgrades = new List<PlayerState.Upgrade>();
        }

        private readonly Dictionary<string, PlayerProfileData> _profilesByUuid = new Dictionary<string, PlayerProfileData>();
        private PlayerProfileData _pendingLocalProfile;
        private bool _localProfileApplied;
        private float _nextProfilePushTime;
        private float _nextDiskSaveTime;
        private bool _dirty;
        private bool _hasLastSentProfileHash;
        private int _lastSentProfileHash;

        public bool HasPendingProfile { get { return _pendingLocalProfile != null; } }

        public void Reset()
        {
            _profilesByUuid.Clear();
            _pendingLocalProfile = null;
            _localProfileApplied = false;
            _nextProfilePushTime = 0f;
            _nextDiskSaveTime = 0f;
            _dirty = false;
            _hasLastSentProfileHash = false;
            _lastSentProfileHash = 0;
        }

        public WorldMetadata LoadSidecarForSave(string saveKey)
        {
            if (string.IsNullOrEmpty(saveKey)) return null;
            string path = GetSidecarPath(saveKey);
            if (!File.Exists(path)) return null;

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                WorldMetadata meta = ImportSidecarBytes(bytes);
                if (meta != null)
                {
                    Plugin.Log.LogInfo(string.Format("[SRMP] Sidecar cargado ({0}): Mundo {1} v{2}, {3} perfiles.",
                        saveKey, meta.ShortWorldId, meta.SaveVersion, _profilesByUuid.Count));
                }
                return meta;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error leyendo sidecar " + saveKey + ": " + ex.Message);
                return null;
            }
        }

        public WorldMetadata ImportSidecarBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 8) return null;
            try
            {
                using (PacketReader pr = new PacketReader(bytes))
                {
                    int fmt = pr.ReadInt32();
                    if (fmt != 1 && fmt != 2) return null;

                    WorldMetadata meta = new WorldMetadata();
                    meta.WorldUUID = pr.ReadString();
                    meta.WorldToken = pr.ReadString();
                    meta.SaveVersion = pr.ReadInt32();
                    meta.CloudSyncEnabled = pr.ReadBool();
                    if (fmt >= 2)
                    {
                        meta.BaseCloudVersion = pr.ReadInt32();
                        meta.LastHostPlayerUuid = pr.ReadString();
                    }

                    int count = pr.ReadInt32();
                    _profilesByUuid.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        PlayerProfileData p = ReadProfile(pr);
                        if (!string.IsNullOrEmpty(p.PlayerUuid))
                        {
                            _profilesByUuid[p.PlayerUuid] = p;
                        }
                    }
                    return meta;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error importando bytes de sidecar: " + ex.Message);
                return null;
            }
        }

        public void CaptureHostProfileIntoCache()
        {
            if (!SessionAuthority.IsLocalAuthority || !WorldSyncController.IsInWorld()) return;
            PlayerProfileData hostProfile = CaptureLocalProfile();
            if (hostProfile != null && !string.IsNullOrEmpty(hostProfile.PlayerUuid))
            {
                _profilesByUuid[hostProfile.PlayerUuid] = hostProfile;
            }
            if (SessionIdentity.CurrentWorld != null)
            {
                SessionIdentity.CurrentWorld.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;
            }
        }

        /// <summary>
        /// If a different player loads a replicated/cloud save as Host (LastHostPlayerUuid != LocalPlayerUuid),
        /// applies this player's personal Vacpack/upgrades/position from the sidecar so they do not inherit the previous Host's gear.
        /// </summary>
        public void ApplyHostProfileIfSwitched(WorldMetadata loadedMeta)
        {
            if (loadedMeta == null || !WorldSyncController.IsInWorld()) return;
            if (string.IsNullOrEmpty(loadedMeta.LastHostPlayerUuid)) return;
            if (loadedMeta.LastHostPlayerUuid == SessionIdentity.LocalPlayerUuid) return;

            PlayerProfileData myProfile;
            if (_profilesByUuid.TryGetValue(SessionIdentity.LocalPlayerUuid, out myProfile) && myProfile != null)
            {
                Plugin.Log.LogInfo("[SRMP] Host diferente detectado (anterior "
                    + (loadedMeta.LastHostPlayerUuid.Length >= 8 ? loadedMeta.LastHostPlayerUuid.Substring(0, 8) : loadedMeta.LastHostPlayerUuid)
                    + "); restaurando perfil personal del nuevo Host.");
                ApplyLocalProfile(myProfile);
            }
            else
            {
                PlayerProfileData fresh = CreateFreshDefaultProfile(SessionIdentity.LocalPlayerUuid);
                _profilesByUuid[SessionIdentity.LocalPlayerUuid] = fresh;
                ApplyLocalProfile(fresh);
            }
            loadedMeta.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;
        }

        public byte[] SerializeSidecarBytes(WorldMetadata meta)
        {
            if (meta == null) return new byte[0];
            if (SessionAuthority.IsLocalAuthority && WorldSyncController.IsInWorld())
            {
                CaptureHostProfileIntoCache();
            }

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(2); // format v2: includes BaseCloudVersion, LastHostPlayerUuid, and Host profile
                pw.WriteString(meta.WorldUUID ?? string.Empty);
                pw.WriteString(meta.WorldToken ?? string.Empty);
                pw.WriteInt32(meta.SaveVersion);
                pw.WriteBool(meta.CloudSyncEnabled);
                pw.WriteInt32(meta.BaseCloudVersion);
                pw.WriteString(meta.LastHostPlayerUuid ?? string.Empty);

                pw.WriteInt32(_profilesByUuid.Count);
                foreach (PlayerProfileData p in _profilesByUuid.Values)
                {
                    WriteProfile(pw, p);
                }
                return pw.ToArray();
            }
        }

        public void SaveSidecarForSave(string saveKey)
        {
            if (!SessionAuthority.IsLocalAuthority || string.IsNullOrEmpty(saveKey)) return;
            WorldMetadata meta = SessionIdentity.CurrentWorld;
            if (meta == null) return;

            try
            {
                string path = GetSidecarPath(saveKey);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                byte[] bytes = SerializeSidecarBytes(meta);
                File.WriteAllBytes(path, bytes);
                _dirty = false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error guardando sidecar " + saveKey + ": " + ex.Message);
            }
        }

        private static string GetSidecarPath(string saveKey)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            string safe = saveKey;
            for (int i = 0; i < invalid.Length; i++)
            {
                safe = safe.Replace(invalid[i], '_');
            }
            return Path.Combine(Path.Combine(BepInEx.Paths.ConfigPath, "SlimeRancherMP_Worlds"), safe + ".srmp");
        }

        public void ApplyPendingProfileIfAny()
        {
            if (_pendingLocalProfile == null || !WorldSyncController.IsInWorld()) return;
            if (SceneContext.Instance.PlayerState == null || SceneContext.Instance.PlayerState.Ammo == null) return;
            PlayerProfileData pending = _pendingLocalProfile;
            _pendingLocalProfile = null;
            ApplyLocalProfile(pending);
            _localProfileApplied = true;
            _nextProfilePushTime = Time.realtimeSinceStartup + 2.0f;
        }

        public void Tick(float now)
        {
            if (SessionAuthority.IsLocalAuthority && _dirty && now >= _nextDiskSaveTime)
            {
                _nextDiskSaveTime = now + 5.0f;
                SaveSidecarForSave(WorldSyncController.CurrentLocalSaveKey);
            }

            if (SessionAuthority.IsClientMode && WorldSyncController.Instance != null && WorldSyncController.Instance.IsClientWorldReady)
            {
                if (_pendingLocalProfile != null)
                {
                    ApplyPendingProfileIfAny();
                    return;
                }
                if (_localProfileApplied && now >= _nextProfilePushTime)
                {
                    _nextProfilePushTime = now + 3.0f;
                    SendLocalProfileToAuthority();
                }
            }
        }

        public Vector3 GetSpawnPositionForPeer(string playerUuid)
        {
            PlayerProfileData profile;
            if (!string.IsNullOrEmpty(playerUuid) && _profilesByUuid.TryGetValue(playerUuid, out profile) && profile != null && profile.Position != Vector3.zero)
            {
                return profile.Position;
            }
            return GetDefaultRanchSpawnPosition();
        }

        public void SendSavedProfileToPeerIfExists(int peerId, string playerUuid)
        {
            if (!SessionAuthority.IsLocalAuthority || string.IsNullOrEmpty(playerUuid)) return;

            PlayerProfileData profile;
            if (!_profilesByUuid.TryGetValue(playerUuid, out profile) || profile == null)
            {
                profile = CreateFreshDefaultProfile(playerUuid);
                _profilesByUuid[playerUuid] = profile;
                Plugin.Log.LogInfo("[SRMP] Creando perfil inicial limpio para jugador " + (playerUuid.Length >= 8 ? playerUuid.Substring(0, 8) : playerUuid));
            }
            else
            {
                Plugin.Log.LogInfo("[SRMP] Restaurando perfil guardado para jugador " + (playerUuid.Length >= 8 ? playerUuid.Substring(0, 8) : playerUuid));
            }

            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                WriteProfile(pw, profile);
                net.SendToPeer(peerId, PacketType.PlayerProfileSync, pw.ToArray());
            }
        }

        private static PlayerProfileData CreateFreshDefaultProfile(string playerUuid)
        {
            PlayerProfileData data = new PlayerProfileData();
            data.PlayerUuid = playerUuid;
            data.InstanceId = SessionIdentity.WorldInstanceId;
            data.Position = GetDefaultRanchSpawnPosition();

            int slotCount = 4;
            if (SceneContext.Instance != null && SceneContext.Instance.PlayerState != null && SceneContext.Instance.PlayerState.Ammo != null)
            {
                slotCount = SceneContext.Instance.PlayerState.Ammo.GetUsableSlotCount();
            }
            data.SlotIds = new int[slotCount];
            data.SlotCounts = new int[slotCount];
            return data;
        }

        private static Vector3 GetDefaultRanchSpawnPosition()
        {
            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                return SceneContext.Instance.Player.transform.position + new Vector3(1.5f, 0.5f, -1.5f);
            }
            return Vector3.zero;
        }

        private static int ComputeProfileFingerprint(PlayerProfileData p)
        {
            if (p == null) return 0;
            unchecked
            {
                int h = 17;
                h = h * 31 + (p.InstanceId != null ? p.InstanceId.GetHashCode() : 0);
                // 0.5m spatial quantization so minor micro-jitter doesn't spam disk/network
                h = h * 31 + Mathf.RoundToInt(p.Position.x * 2f);
                h = h * 31 + Mathf.RoundToInt(p.Position.y * 2f);
                h = h * 31 + Mathf.RoundToInt(p.Position.z * 2f);
                if (p.SlotIds != null && p.SlotCounts != null)
                {
                    int n = Math.Min(p.SlotIds.Length, p.SlotCounts.Length);
                    h = h * 31 + n;
                    for (int i = 0; i < n; i++)
                    {
                        h = h * 31 + p.SlotIds[i];
                        h = h * 31 + p.SlotCounts[i];
                    }
                }
                if (p.Upgrades != null)
                {
                    h = h * 31 + p.Upgrades.Count;
                    for (int i = 0; i < p.Upgrades.Count; i++)
                    {
                        h = h * 31 + (int)p.Upgrades[i];
                    }
                }
                return h;
            }
        }

        private static bool AreProfilesEquivalent(PlayerProfileData a, PlayerProfileData b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (!string.Equals(a.InstanceId, b.InstanceId, StringComparison.Ordinal)) return false;
            if ((a.Position - b.Position).sqrMagnitude > 0.25f) return false;

            int lenA = a.SlotIds != null ? a.SlotIds.Length : 0;
            int lenB = b.SlotIds != null ? b.SlotIds.Length : 0;
            if (lenA != lenB) return false;
            for (int i = 0; i < lenA; i++)
            {
                if (a.SlotIds[i] != b.SlotIds[i] || a.SlotCounts[i] != b.SlotCounts[i]) return false;
            }

            int upA = a.Upgrades != null ? a.Upgrades.Count : 0;
            int upB = b.Upgrades != null ? b.Upgrades.Count : 0;
            if (upA != upB) return false;
            for (int i = 0; i < upA; i++)
            {
                if (a.Upgrades[i] != b.Upgrades[i]) return false;
            }
            return true;
        }

        public void SendLocalProfileToAuthority()
        {
            if (!SessionAuthority.IsClientMode || !WorldSyncController.IsInWorld()) return;
            if (!_localProfileApplied || _pendingLocalProfile != null) return;
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            PlayerProfileData profile = CaptureLocalProfile();
            if (profile == null) return;

            int hash = ComputeProfileFingerprint(profile);
            if (_hasLastSentProfileHash && hash == _lastSentProfileHash)
            {
                return;
            }
            _hasLastSentProfileHash = true;
            _lastSentProfileHash = hash;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                WriteProfile(pw, profile);
                net.SendReliable(PacketType.PlayerProfileSync, pw.ToArray(), -1);
            }
        }

        public bool HandlePacket(PacketType type, int senderPeerId, PacketReader pr)
        {
            if (type != PacketType.PlayerProfileSync) return false;

            PlayerProfileData profile = ReadProfile(pr);
            if (profile == null || string.IsNullOrEmpty(profile.PlayerUuid)) return true;

            if (SessionAuthority.IsLocalAuthority)
            {
                // Verify senderPeerId actually owns profile.PlayerUuid (prevents cross-player profile spoofing)
                NetworkManager net = NetworkManager.Instance;
                if (net != null)
                {
                    RemotePlayerInfo senderInfo = net.FindPlayerByPeerId(senderPeerId);
                    if (senderInfo == null || !string.Equals(senderInfo.PlayerUuid, profile.PlayerUuid, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                PlayerProfileData existing;
                if (!_profilesByUuid.TryGetValue(profile.PlayerUuid, out existing) || !AreProfilesEquivalent(existing, profile))
                {
                    _profilesByUuid[profile.PlayerUuid] = profile;
                    _dirty = true;
                }
            }
            else if (profile.PlayerUuid == SessionIdentity.LocalPlayerUuid)
            {
                if (WorldSyncController.Instance != null
                    && WorldSyncController.Instance.IsClientWorldReady
                    && WorldSyncController.IsInWorld()
                    && SceneContext.Instance.PlayerState != null
                    && SceneContext.Instance.PlayerState.Ammo != null)
                {
                    ApplyLocalProfile(profile);
                    _localProfileApplied = true;
                    _nextProfilePushTime = Time.realtimeSinceStartup + 2.0f;
                }
                else
                {
                    _pendingLocalProfile = profile;
                }
            }
            return true;
        }

        private static PlayerProfileData CaptureLocalProfile()
        {
            PlayerState ps = SceneContext.Instance.PlayerState;
            GameObject player = SceneContext.Instance.Player;
            PlayerModel pm = SceneContext.Instance.GameModel != null ? SceneContext.Instance.GameModel.GetPlayerModel() : null;
            if (ps == null || player == null) return null;

            PlayerProfileData data = new PlayerProfileData();
            data.PlayerUuid = SessionIdentity.LocalPlayerUuid;
            data.InstanceId = SessionIdentity.LocalInstanceId;
            data.Position = player.transform.position;

            Ammo ammo = ps.Ammo;
            if (ammo != null)
            {
                int slotCount = ammo.GetUsableSlotCount();
                data.SlotIds = new int[slotCount];
                data.SlotCounts = new int[slotCount];
                for (int i = 0; i < slotCount; i++)
                {
                    data.SlotIds[i] = (int)ammo.GetSlotName(i);
                    data.SlotCounts[i] = ammo.GetSlotCount(i);
                }
            }
            else
            {
                data.SlotIds = new int[0];
                data.SlotCounts = new int[0];
            }

            if (pm != null && pm.upgrades != null)
            {
                data.Upgrades.AddRange(pm.upgrades);
            }
            return data;
        }

        private static void ApplyLocalProfile(PlayerProfileData profile)
        {
            if (!WorldSyncController.IsInWorld()) return;
            PlayerState ps = SceneContext.Instance.PlayerState;
            GameObject player = SceneContext.Instance.Player;
            if (ps == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                SessionIdentity.LocalInstanceId = SessionIdentity.NormalizeInstanceId(profile.InstanceId);
                if (player != null && profile.Position != Vector3.zero)
                {
                    vp_FPController ctrl = player.GetComponent<vp_FPController>();
                    if (ctrl != null) ctrl.SetPosition(profile.Position);
                    else player.transform.position = profile.Position;
                }

                // Reset inherited Host upgrades before applying this player's personal upgrades
                // so new/returning clients get their exact personal gear and Vacpack slot capacities.
                PlayerModel pm = SceneContext.Instance.GameModel != null ? SceneContext.Instance.GameModel.GetPlayerModel() : null;
                if (pm != null)
                {
                    pm.maxHealth = 100;
                    pm.maxEnergy = 100;
                    pm.maxAmmo = 20;
                    pm.hasJetpack = false;
                    pm.jetpackEfficiency = 1f;
                    pm.runEfficiency = 1f;
                    pm.hasAirBurst = false;
                    pm.SetUpgrades(new List<PlayerState.Upgrade>(profile.Upgrades));
                    pm.currHealth = Mathf.Min(pm.currHealth, pm.maxHealth);
                    pm.currEnergy = Mathf.Min(pm.currEnergy, pm.maxEnergy);
                    if (CheckAllUpgradeLockersMethod != null)
                    {
                        CheckAllUpgradeLockersMethod.Invoke(ps, null);
                    }
                }
                else
                {
                    for (int i = 0; i < profile.Upgrades.Count; i++)
                    {
                        if (!ps.HasUpgrade(profile.Upgrades[i]))
                        {
                            ps.AddUpgrade(profile.Upgrades[i]);
                        }
                    }
                }

                Ammo ammo = ps.Ammo;
                if (ammo != null && profile.SlotIds != null && profile.SlotCounts != null)
                {
                    ammo.Clear();
                    int n = System.Math.Min(ammo.GetUsableSlotCount(), profile.SlotIds.Length);
                    for (int i = 0; i < n; i++)
                    {
                        Identifiable.Id id = (Identifiable.Id)profile.SlotIds[i];
                        int count = profile.SlotCounts[i];
                        if (id != Identifiable.Id.NONE && count > 0)
                        {
                            ammo.MaybeAddToSpecificSlot(id, null, i, count, true);
                        }
                    }
                }
                Plugin.Log.LogInfo(string.Format("[SRMP] Perfil aplicado (pos={0}, slots={1}, upgrades={2}).",
                    profile.Position, profile.SlotIds != null ? profile.SlotIds.Length : 0, profile.Upgrades.Count));
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void WriteProfile(PacketWriter pw, PlayerProfileData profile)
        {
            pw.WriteString(profile.PlayerUuid);
            pw.WriteString(SessionIdentity.NormalizeInstanceId(profile.InstanceId));
            pw.WriteVector3(profile.Position);

            int slotCount = profile.SlotIds != null ? profile.SlotIds.Length : 0;
            pw.WriteInt32(slotCount);
            for (int i = 0; i < slotCount; i++)
            {
                pw.WriteInt32(profile.SlotIds[i]);
                pw.WriteInt32(profile.SlotCounts[i]);
            }

            pw.WriteInt32(profile.Upgrades.Count);
            for (int i = 0; i < profile.Upgrades.Count; i++)
            {
                pw.WriteInt32((int)profile.Upgrades[i]);
            }
        }

        private static PlayerProfileData ReadProfile(PacketReader pr)
        {
            PlayerProfileData data = new PlayerProfileData();
            data.PlayerUuid = pr.ReadString();
            data.InstanceId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
            data.Position = pr.ReadVector3();

            int slotCount = pr.ReadInt32();
            if (slotCount < 0 || slotCount > 32) return null;
            data.SlotIds = new int[slotCount];
            data.SlotCounts = new int[slotCount];
            for (int i = 0; i < slotCount; i++)
            {
                data.SlotIds[i] = pr.ReadInt32();
                data.SlotCounts[i] = pr.ReadInt32();
            }

            int upCount = pr.ReadInt32();
            if (upCount < 0 || upCount > 128) return null;
            for (int i = 0; i < upCount; i++)
            {
                data.Upgrades.Add((PlayerState.Upgrade)pr.ReadInt32());
            }
            return data;
        }
    }
}
