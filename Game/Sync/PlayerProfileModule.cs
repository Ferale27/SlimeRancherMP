using System.Collections.Generic;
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

        public bool HasPendingProfile { get { return _pendingLocalProfile != null; } }

        public void Reset()
        {
            _profilesByUuid.Clear();
            _pendingLocalProfile = null;
            _localProfileApplied = false;
            _nextProfilePushTime = 0f;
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
            // Find a main Ranch plot (prefer plot01) so new clients spawn in the Ranch courtyard
            // rather than on top of the Host if the Host is exploring far away.
            LandPlotLocation[] plots = Object.FindObjectsOfType<LandPlotLocation>();
            LandPlotLocation fallback = null;
            for (int i = 0; i < plots.Length; i++)
            {
                LandPlotLocation loc = plots[i];
                if (loc == null || string.IsNullOrEmpty(loc.id)) continue;
                if (loc.id == "plot01" || loc.id == "plot02")
                {
                    return loc.transform.position + new Vector3(0f, 1.5f, -5.5f);
                }
                if (fallback == null) fallback = loc;
            }
            if (fallback != null)
            {
                return fallback.transform.position + new Vector3(0f, 1.5f, -5.5f);
            }

            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                return SceneContext.Instance.Player.transform.position + Vector3.back * 2.5f;
            }
            return Vector3.zero;
        }

        public void SendLocalProfileToAuthority()
        {
            if (!SessionAuthority.IsClientMode || !WorldSyncController.IsInWorld()) return;
            if (!_localProfileApplied || _pendingLocalProfile != null) return;
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            PlayerProfileData profile = CaptureLocalProfile();
            if (profile == null) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                WriteProfile(pw, profile);
                net.SendReliable(PacketType.PlayerProfileSync, pw.ToArray(), -1);
            }
        }

        public bool HandlePacket(PacketType type, PacketReader pr)
        {
            if (type != PacketType.PlayerProfileSync) return false;

            PlayerProfileData profile = ReadProfile(pr);
            if (string.IsNullOrEmpty(profile.PlayerUuid)) return true;

            if (SessionAuthority.IsLocalAuthority)
            {
                _profilesByUuid[profile.PlayerUuid] = profile;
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
                Plugin.Log.LogInfo(string.Format("[SRMP] Perfil aplicado (pos={0}, slots={1}).",
                    profile.Position, profile.SlotIds != null ? profile.SlotIds.Length : 0));

                for (int i = 0; i < profile.Upgrades.Count; i++)
                {
                    if (!ps.HasUpgrade(profile.Upgrades[i]))
                    {
                        ps.AddUpgrade(profile.Upgrades[i]);
                    }
                }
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
            data.SlotIds = new int[slotCount];
            data.SlotCounts = new int[slotCount];
            for (int i = 0; i < slotCount; i++)
            {
                data.SlotIds[i] = pr.ReadInt32();
                data.SlotCounts[i] = pr.ReadInt32();
            }

            int upCount = pr.ReadInt32();
            for (int i = 0; i < upCount; i++)
            {
                data.Upgrades.Add((PlayerState.Upgrade)pr.ReadInt32());
            }
            return data;
        }
    }
}
