using System;
using System.Reflection;
using MonomiPark.SlimeRancher;
using MonomiPark.SlimeRancher.DataModel;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Core;
using SlimeRancherMP.Game.Sync;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game
{
    /// <summary>
    /// Modular world synchronization coordinator (v0.3.0).
    /// Delegates actor sync, ranch plots/economy, world progression, save replication,
    /// and per-player profiles to dedicated modules decoupled from transport role.
    /// </summary>
    public sealed class WorldSyncController : MonoBehaviour
    {
        public static WorldSyncController Instance { get; private set; }

        public const string RemoteGameName = "__SRMP_REMOTE_GAME__";
        public const string RemoteSaveName = "__SRMP_REMOTE__";
        public const string RemoteGameId = "__SRMP_REMOTE_ID__";

        private static readonly FieldInfo AutoSaveCurrentGameIdField =
            typeof(AutoSaveDirector).GetField("currentGameId", BindingFlags.Instance | BindingFlags.NonPublic);

        private static int _applyingRemoteDepth;
        public static bool IsApplyingRemote { get { return _applyingRemoteDepth > 0; } }
        public static byte[] PendingRemoteSaveBytes { get; private set; }
        public bool IsClientWorldReady { get; private set; }

        public static bool IsClientExpelling { get; set; }
        public static GameObject LastClientExpelledObj { get; set; }
        public static bool IsSuppressingPuppetVacRelease { get; set; }
        public static bool IsLocalDeathFastForward { get; set; }
        public static bool IsSuppressingRemotePodSpawns { get; set; }
        public static string CurrentLocalSaveKey { get; set; }

        private readonly ActorSyncModule _actors = new ActorSyncModule();
        private readonly RanchModule _ranch = new RanchModule();
        private readonly WorldProgressModule _progress = new WorldProgressModule();
        private readonly SaveSyncModule _saves = new SaveSyncModule();
        private readonly PlayerProfileModule _profiles = new PlayerProfileModule();
        private readonly RemoteRegionModule _regions = new RemoteRegionModule();
        private readonly GlintSyncModule _glints = new GlintSyncModule();

        public GlintSyncModule Glints { get { return _glints; } }

        private float _nextPlayerSendTime;
        private float _nextAvatarCheckTime;
        private bool _wasInWorld;
        private vp_FPCamera _cachedCamera;
        private vp_FPController _cachedController;
        private vp_FPPlayerEventHandler _cachedEvents;
        private WeaponVacuum _cachedVac;
        private GameObject _cachedPlayerObj;
        private float _lastLocalShootTime = -10f;

        public static void BeginApplyingRemote()
        {
            _applyingRemoteDepth++;
        }

        public static void EndApplyingRemote()
        {
            if (_applyingRemoteDepth > 0) _applyingRemoteDepth--;
        }

        public static void SetPendingRemoteSave(byte[] rawBytes)
        {
            PendingRemoteSaveBytes = rawBytes;
            if (Instance != null)
            {
                Instance.IsClientWorldReady = false;
            }
        }

        public static void ClearPendingRemoteSave()
        {
            PendingRemoteSaveBytes = null;
        }

        public static bool IsLoadedFromRemoteMemory(AutoSaveDirector asd)
        {
            if (asd == null) return false;
            if (AutoSaveCurrentGameIdField != null)
            {
                string curId = AutoSaveCurrentGameIdField.GetValue(asd) as string;
                if (string.Equals(curId, RemoteGameId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            if (asd.SavedGame != null && asd.SavedGame.GameState != null)
            {
                string gameName = asd.SavedGame.GameState.gameName;
                if (string.Equals(gameName, RemoteGameName, StringComparison.Ordinal)
                    || string.Equals(gameName, RemoteSaveName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Re-binds an in-memory loaded SavedGame (from host migration or cloud download)
        /// to a real local save slot (SRMP_&lt;ShortWorldId&gt;) so autosaves and Save &amp; Quit persist to disk.
        /// </summary>
        public static string RebindLoadedSaveToLocalSlot(WorldMetadata meta)
        {
            string shortId = (meta != null && !string.IsNullOrEmpty(meta.ShortWorldId))
                ? meta.ShortWorldId
                : "World";
            string localSlotName = "SRMP_" + shortId;

            AutoSaveDirector asd = (GameContext.Instance != null) ? GameContext.Instance.AutoSaveDirector : null;
            string boundDisplayName = string.Empty;
            if (asd != null)
            {
                if (asd.SavedGame != null && asd.SavedGame.GameState != null)
                {
                    asd.SavedGame.GameState.gameName = localSlotName;

                    string curDisplay = asd.SavedGame.GameState.displayName;
                    if (string.IsNullOrEmpty(curDisplay)
                        || string.Equals(curDisplay, RemoteGameName, StringComparison.Ordinal)
                        || string.Equals(curDisplay, RemoteSaveName, StringComparison.Ordinal))
                    {
                        curDisplay = "MP " + shortId;
                    }
                    else if (!asd.GameExists(localSlotName) && !asd.DisplayNameAvailable(curDisplay))
                    {
                        string tagged = curDisplay + " (MP " + shortId + ")";
                        curDisplay = tagged;
                    }
                    asd.SavedGame.GameState.displayName = curDisplay;
                    boundDisplayName = curDisplay;
                }

                if (AutoSaveCurrentGameIdField != null)
                {
                    string curId = AutoSaveCurrentGameIdField.GetValue(asd) as string;
                    if (string.Equals(curId, RemoteGameId, StringComparison.Ordinal))
                    {
                        AutoSaveCurrentGameIdField.SetValue(asd, null);
                    }
                }
            }

            CurrentLocalSaveKey = localSlotName;
            Plugin.Log.LogInfo(string.Format(
                "[SRMP] Slot de guardado local vinculado a '{0}' (display: '{1}').",
                localSlotName, boundDisplayName));
            return localSlotName;
        }

        public static void DestroyTempClientObject(GameObject obj)
        {
            if (obj == null) return;
            BeginApplyingRemote();
            try
            {
                Destroyer.DestroyActor(obj, "SRMP.ClientExpelReplace", true);
            }
            finally
            {
                EndApplyingRemote();
            }
        }

        /// <summary>
        /// Clamps an expelled/released world position against terrain and solid walls
        /// from the player's eye/chest line so items never spawn below one-sided ground colliders.
        /// </summary>
        public static Vector3 ClampSafeSpawnPosition(Vector3 desiredPos, ref Vector3 vel)
        {
            if (SceneContext.Instance == null || SceneContext.Instance.Player == null) return desiredPos;
            GameObject player = SceneContext.Instance.Player;

            Vector3 origin = Camera.main != null
                ? Camera.main.transform.position
                : (player.transform.position + Vector3.up * 1.35f);

            Vector3 delta = desiredPos - origin;
            float dist = delta.magnitude;
            if (dist > 0.05f)
            {
                Vector3 dir = delta / dist;
                RaycastHit[] hits = Physics.RaycastAll(origin, dir, dist + 0.35f, ~0, QueryTriggerInteraction.Ignore);
                float bestDist = float.MaxValue;
                bool foundHit = false;
                RaycastHit bestHit = default(RaycastHit);

                for (int i = 0; i < hits.Length; i++)
                {
                    Collider col = hits[i].collider;
                    if (col == null) continue;
                    if (col.transform.IsChildOf(player.transform)) continue;
                    if (col.GetComponentInParent<Identifiable>() != null) continue;
                    if (hits[i].distance < bestDist)
                    {
                        bestDist = hits[i].distance;
                        bestHit = hits[i];
                        foundHit = true;
                    }
                }

                if (foundHit)
                {
                    desiredPos = bestHit.point + bestHit.normal * 0.32f;
                    float intoSurface = Vector3.Dot(vel, bestHit.normal);
                    if (intoSurface < 0f)
                    {
                        vel = Vector3.ProjectOnPlane(vel, bestHit.normal) + bestHit.normal * 1.25f;
                    }
                }
            }

            float minFloorY = player.transform.position.y + 0.25f;
            if (vel.y < -0.5f && desiredPos.y < minFloorY)
            {
                desiredPos.y = minFloorY;
            }

            // Second pass: if shooting fast downward toward nearby floor mesh, lift above impact and soften downward velocity
            if (vel.sqrMagnitude > 1.0f && vel.y < -1.0f)
            {
                Vector3 velDir = vel.normalized;
                RaycastHit[] velHits = Physics.RaycastAll(desiredPos + Vector3.up * 0.2f, velDir, 1.0f, ~0, QueryTriggerInteraction.Ignore);
                float bestVelDist = float.MaxValue;
                bool foundVelHit = false;
                RaycastHit bestVelHit = default(RaycastHit);
                for (int i = 0; i < velHits.Length; i++)
                {
                    Collider col = velHits[i].collider;
                    if (col == null) continue;
                    if (col.transform.IsChildOf(player.transform)) continue;
                    if (col.GetComponentInParent<Identifiable>() != null) continue;
                    if (velHits[i].distance < bestVelDist)
                    {
                        bestVelDist = velHits[i].distance;
                        bestVelHit = velHits[i];
                        foundVelHit = true;
                    }
                }
                if (foundVelHit)
                {
                    desiredPos = bestVelHit.point + bestVelHit.normal * 0.35f;
                    float intoGround = Vector3.Dot(vel, bestVelHit.normal);
                    if (intoGround < 0f)
                    {
                        vel = Vector3.ProjectOnPlane(vel, bestVelHit.normal) + bestVelHit.normal * 1.5f;
                    }
                }
            }

            return desiredPos;
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        public static bool IsLoadingWorld()
        {
            return GameContext.Instance != null
                && GameContext.Instance.AutoSaveDirector != null
                && GameContext.Instance.AutoSaveDirector.IsLoadingGame();
        }

        public static bool IsInWorld()
        {
            if (Levels.isSpecial() || IsLoadingWorld()) return false;
            return SceneContext.Instance != null
                && SceneContext.Instance.Player != null
                && SceneContext.Instance.GameModel != null
                && SceneContext.Instance.GameModel.GetWorldModel() != null
                && SceneContext.Instance.GameModel.GetPlayerModel() != null;
        }

        public static bool IsCrateIdent(Identifiable.Id id)
        {
            return Identifiable.STANDARD_CRATE_CLASS.Contains(id)
                || id == Identifiable.Id.CRATE_PARTY_01
                || id == Identifiable.Id.DAILY_EXCHANGE_CRATE
                || id == Identifiable.Id.SPECIAL_EXCHANGE_CRATE;
        }

        public static bool IsSyncableIdent(Identifiable.Id id)
        {
            return Identifiable.IsSlime(id)
                || Identifiable.IsPlort(id)
                || Identifiable.IsFood(id)
                || IsCrateIdent(id)
                || Identifiable.IsOrnament(id)
                || Identifiable.IsToy(id)
                || Identifiable.IsEcho(id)
                || Identifiable.IsEchoNote(id);
        }

        public void ResetSyncState()
        {
            _applyingRemoteDepth = 0;
            IsClientWorldReady = false;
            PendingRemoteSaveBytes = null;
            IsClientExpelling = false;
            LastClientExpelledObj = null;
            IsSuppressingPuppetVacRelease = false;
            IsLocalDeathFastForward = false;
            IsSuppressingRemotePodSpawns = false;
            _actors.Reset();
            _progress.Reset();
            _saves.Reset();
            _profiles.Reset();
            _regions.Reset();
            _glints.Reset();
            _wasInWorld = false;
            SceneRegistry.Invalidate();
        }

        private void Update()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive)
            {
                _wasInWorld = false;
                return;
            }

            if (!IsInWorld())
            {
                if (_wasInWorld && Levels.isSpecial())
                {
                    bool isLoading = GameContext.Instance != null
                        && GameContext.Instance.AutoSaveDirector != null
                        && GameContext.Instance.AutoSaveDirector.IsLoadingGame();
                    if (!isLoading)
                    {
                        _wasInWorld = false;
                        net.AddSystemChat("Has salido del mundo; sesion multijugador cerrada.");
                        net.Shutdown();
                    }
                }
                return;
            }

            if (SessionAuthority.IsClientMode && !IsClientWorldReady)
            {
                return;
            }

            _wasInWorld = true;

            if (SessionAuthority.IsClientMode && IsClientWorldReady)
            {
                if (_profiles.HasPendingProfile) _profiles.ApplyPendingProfileIfAny();
                if (_progress.HasPendingWorldModel) _progress.ApplyPendingWorldModelIfAny();
                if (_progress.HasPendingExchange) _progress.ApplyPendingExchangeIfAny();
            }

            // Keep simulation running even if a player opens the Escape pause menu
            if (Time.timeScale != 1f)
            {
                Time.timeScale = 1f;
            }

            float now = Time.realtimeSinceStartup;

            if (now >= _nextAvatarCheckTime)
            {
                _nextAvatarCheckTime = now + 0.5f;
                net.EnsureAllAvatars();
            }

            float tickInterval = 1f / Mathf.Clamp(Plugin.Instance != null ? Plugin.Instance.TickRateHz.Value : 30, 5, 60);
            if (ShouldSendImmediateVacUpdate() || now >= _nextPlayerSendTime)
            {
                if (_nextPlayerSendTime <= 0f || (now - _nextPlayerSendTime) > tickInterval * 2f)
                {
                    _nextPlayerSendTime = now + tickInterval;
                }
                else if (now >= _nextPlayerSendTime)
                {
                    _nextPlayerSendTime += tickInterval;
                }
                SendLocalPlayerTransform(net);
            }

            _saves.Tick(net, _profiles);
            _regions.Tick(net, now);
            _actors.Tick(net, now);
            _glints.Tick(now);
            _progress.Tick(net, now);
            _profiles.Tick(now);
        }

        private void CachePlayerComponents()
        {
            GameObject player = SceneContext.Instance.Player;
            if (player != _cachedPlayerObj)
            {
                _cachedPlayerObj = player;
                _cachedCamera = player != null ? player.GetComponentInChildren<vp_FPCamera>() : null;
                _cachedController = player != null ? player.GetComponent<vp_FPController>() : null;
                _cachedEvents = player != null ? player.GetComponent<vp_FPPlayerEventHandler>() : null;
                _cachedVac = player != null ? player.GetComponentInChildren<WeaponVacuum>() : null;
            }
        }

        private byte _lastSentVacFlags;

        private bool ShouldSendImmediateVacUpdate()
        {
            CachePlayerComponents();
            if (_cachedPlayerObj == null) return false;
            byte vacFlags = 0;
            if (_cachedVac != null && _cachedVac.InVacMode()) vacFlags |= RemotePlayerAvatar.FlagVacSuck;
            if ((Time.realtimeSinceStartup - _lastLocalShootTime) <= 0.18f) vacFlags |= RemotePlayerAvatar.FlagVacShoot;
            if (_cachedVac != null && _cachedVac.IsHolding()) vacFlags |= RemotePlayerAvatar.FlagVacHolding;
            return vacFlags != _lastSentVacFlags;
        }

        private void SendLocalPlayerTransform(NetworkManager net)
        {
            CachePlayerComponents();
            if (_cachedPlayerObj == null) return;

            Vector3 pos = _cachedPlayerObj.transform.position;
            float yaw = _cachedPlayerObj.transform.eulerAngles.y;
            float pitch = _cachedCamera != null ? _cachedCamera.Pitch : 0f;
            bool vacActive = _cachedVac != null && _cachedVac.InVacMode();
            int regionSetId = SceneContext.Instance.RegionRegistry != null
                ? (int)SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId()
                : (int)RegionRegistry.RegionSetId.HOME;

            byte animFlags = RemotePlayerAvatar.FlagHasExtendedState;
            if (vacActive) animFlags |= RemotePlayerAvatar.FlagVacSuck;
            if ((Time.realtimeSinceStartup - _lastLocalShootTime) <= 0.18f) animFlags |= RemotePlayerAvatar.FlagVacShoot;
            if (_cachedVac != null && _cachedVac.IsHolding()) animFlags |= RemotePlayerAvatar.FlagVacHolding;
            _lastSentVacFlags = (byte)(animFlags & (RemotePlayerAvatar.FlagVacSuck | RemotePlayerAvatar.FlagVacShoot | RemotePlayerAvatar.FlagVacHolding));
            if (_cachedController == null || _cachedController.Grounded) animFlags |= RemotePlayerAvatar.FlagGrounded;
            if (_cachedEvents != null)
            {
                if (_cachedEvents.Run != null && _cachedEvents.Run.Active) animFlags |= RemotePlayerAvatar.FlagSprinting;
                if (_cachedEvents.Jetpack != null && _cachedEvents.Jetpack.Active) animFlags |= RemotePlayerAvatar.FlagJetpacking;
                if (_cachedEvents.Jump != null && _cachedEvents.Jump.Active) animFlags |= RemotePlayerAvatar.FlagJumping;
            }
            Vector3 vel = _cachedController != null ? _cachedController.Velocity : Vector3.zero;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(net.LocalPlayerId);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteVector3(pos);
                pw.WriteSingle(yaw);
                pw.WriteSingle(pitch);
                pw.WriteBool(vacActive);
                pw.WriteInt32(regionSetId);
                pw.WriteByte(animFlags);
                pw.WriteVector3(vel);
                net.SendUnreliable(PacketType.PlayerTransform, pw.ToArray(), -1);
            }
        }

        public void SaveHostSidecarNow()
        {
            if (SessionAuthority.IsLocalAuthority && !string.IsNullOrEmpty(CurrentLocalSaveKey))
            {
                _profiles.SaveSidecarForSave(CurrentLocalSaveKey);
                NetworkManager net = NetworkManager.Instance;
                bool hasPeers = net != null && net.PlayerCount > 1;
                bool cloudEnabled = SessionIdentity.CurrentWorld != null && SessionIdentity.CurrentWorld.CloudSyncEnabled;
                if (hasPeers || cloudEnabled)
                {
                    _saves.BroadcastWorldReplicaAsync(_profiles, false);
                }
            }
        }

        public void TriggerManualCloudUpload()
        {
            if (SessionAuthority.IsLocalAuthority && IsInWorld())
            {
                _saves.BroadcastWorldReplicaAsync(_profiles, true);
            }
        }

        public void TriggerManualCloudDownload()
        {
            if (Plugin.Instance == null || SessionIdentity.CurrentWorld == null) return;
            CloudSyncClient.DownloadLatestAsync(Plugin.Instance.CloudSyncUrl.Value, SessionIdentity.CurrentWorld);
        }

        public void PromoteClientWorldToAuthority()
        {
            PendingRemoteSaveBytes = null;
            IsClientWorldReady = false;
            IsClientExpelling = false;
            LastClientExpelledObj = null;
            IsSuppressingPuppetVacRelease = false;
            IsLocalDeathFastForward = false;
            IsSuppressingRemotePodSpawns = false;

            _actors.PromoteClientActorsToHostAuthority();
            _glints.PromoteClientToAuthority();
            _regions.Reset();
            _progress.Reset();
            SceneRegistry.RebuildNow();

            WorldMetadata meta = SessionIdentity.CurrentWorld ?? WorldMetadata.CreateNew(false);
            meta.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;
            RebindLoadedSaveToLocalSlot(meta);
            _profiles.CaptureHostProfileIntoCache();
            _profiles.SaveSidecarForSave(CurrentLocalSaveKey);
        }

        public void SendWorldModelToPeer(int peerId)
        {
            _progress.SendWorldModelToPeer(NetworkManager.Instance, peerId);
        }

        public int LastReplicatedSaveVersion { get { return _saves.LastReplicatedSaveVersion; } }

        public WorldMetadata LoadHostSidecarForCurrentSave()
        {
            return _profiles.LoadSidecarForSave(CurrentLocalSaveKey);
        }

        public void ApplyHostProfileIfSwitched(WorldMetadata meta)
        {
            _profiles.ApplyHostProfileIfSwitched(meta);
        }

        public Vector3 GetInitialSpawnPositionForPeer(string peerUuid)
        {
            return _profiles.GetSpawnPositionForPeer(peerUuid);
        }

        public void SendInitialWorldToPeer(int peerId, string peerUuid)
        {
            _saves.SendWorldSaveToPeer(peerId, _actors);
            _profiles.SendSavedProfileToPeerIfExists(peerId, peerUuid);
            _progress.SendWorldModelToPeer(NetworkManager.Instance, peerId);
        }

        public void OnLocalGameLoaded()
        {
            SceneRegistry.RebuildNow();

            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive) return;

            if (SessionAuthority.IsClientMode)
            {
                IsClientWorldReady = true;
                _actors.IndexLoadedClientActors();
                net.EnsureAllAvatars();
                _profiles.ApplyPendingProfileIfAny();
                _progress.ApplyPendingWorldModelIfAny();
                _progress.ApplyPendingExchangeIfAny();
                _glints.RequestSnapshotFromHost();
                net.AddSystemChat("Mundo sincronizado correctamente.");
                Plugin.Log.LogInfo("[SRMP] Cliente cargo partida remota. Actores indexados: " + _actors.IndexedRemoteActorCount);
            }
            else if (SessionAuthority.IsLocalAuthority)
            {
                if (!string.IsNullOrEmpty(CurrentLocalSaveKey))
                {
                    WorldMetadata loadedMeta = _profiles.LoadSidecarForSave(CurrentLocalSaveKey);
                    if (loadedMeta != null)
                    {
                        _profiles.ApplyHostProfileIfSwitched(loadedMeta);
                        SessionAuthority.UpdateWorldMetadata(loadedMeta);
                    }
                    else
                    {
                        SaveHostSidecarNow();
                    }
                }
                foreach (RemotePlayerInfo rp in net.RemotePlayers)
                {
                    SendInitialWorldToPeer(rp.PlayerId, rp.PlayerUuid);
                }
            }
        }

        public void ApplyInitialWorldState(double worldTime, int currency)
        {
            if (!IsInWorld()) return;
            if (Plugin.Instance != null && Plugin.Instance.SyncTime.Value)
            {
                WorldProgressModule.ApplyRemoteWorldTime(worldTime, true);
            }
            if (Plugin.Instance != null && Plugin.Instance.SharedMoney.Value)
            {
                RanchModule.ApplyRemoteCurrency(currency);
            }
        }

        // --- Forwarding API for GamePatches & PuppetActor ---

        public void RegisterOrDeduplicateClientActor(long actorId, Identifiable.Id ident, GameObject go)
        {
            _actors.RegisterOrDeduplicateClientActor(actorId, ident, go);
        }

        public bool IsHostActorOwnedByClient(GameObject go) { return _actors.IsHostActorOwnedByClient(go); }
        public long GetMappedHostActorId(GameObject obj) { return _actors.GetMappedHostActorId(obj); }
        public void ReleaseOwnershipsForPeer(int peerId)
        {
            _actors.ReleaseOwnershipsForPeer(peerId);
            _regions.ReleasePeer(peerId);
        }
        public void OnHostRegionUnproxied(Region region) { _regions.OnRegionUnproxied(region); }
        public void OnHostRegionProxyRefChanged(Region region) { _regions.OnRegionProxyRefChanged(region); }
        public void OnHostRegionSetDeactivated(Region region) { _regions.OnRegionSetDeactivated(region); }
        public void ClaimActorOwnership(long hostActorId) { _actors.ClaimActorOwnership(hostActorId); }
        public void SendOwnedActorUpdate(long hostActorId, Vector3 pos, Quaternion rot) { _actors.SendOwnedActorUpdate(hostActorId, pos, rot); }
        public void ReleaseActorOwnership(long hostActorId, Vector3 pos, Quaternion rot, Vector3 vel) { _actors.ReleaseActorOwnership(hostActorId, pos, rot, vel); }
        public void RequestHostSpawnActor(Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot, Vector3 vel) { _actors.RequestHostSpawnActor(ident, reg, pos, rot, vel); }
        public void RequestHostSpawnActor(Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot, Vector3 vel, bool hasEmotions, float hunger, float agitation, float fear) { _actors.RequestHostSpawnActor(ident, reg, pos, rot, vel, hasEmotions, hunger, agitation, fear); }
        public void RequestBreakCrateOnHost(long hostActorId) { _actors.RequestBreakCrateOnHost(hostActorId); }
        public void NotifyLocalActorSpawned(long actorId, Identifiable.Id ident, RegionRegistry.RegionSetId reg, Vector3 pos, Quaternion rot, GameObject go) { _actors.NotifyLocalActorSpawned(actorId, ident, reg, pos, rot, go); }
        public void NotifyLocalActorDestroyed(GameObject actorObj) { _actors.NotifyLocalActorDestroyed(actorObj); }
        public void NotifyLocalVacExpelled()
        {
            _lastLocalShootTime = Time.realtimeSinceStartup;
            _nextPlayerSendTime = 0f;
            _profiles.SendLocalProfileToAuthority();
        }

        public void NotifyLocalCurrencyChanged(int newTotal, int delta) { _ranch.NotifyLocalCurrencyChanged(newTotal, delta); }
        public void NotifyLocalPlortSold(Identifiable.Id id, int count) { _ranch.NotifyLocalPlortSold(id, count); }
        public void NotifyHostMarketReset(WorldModel wm, int day) { _ranch.NotifyHostMarketReset(wm, day); }
        public void NotifyLocalSiloChanged(SiloStorage silo) { _ranch.NotifyLocalSiloChanged(silo); }
        public void NotifyLocalGadgetPlaced(GadgetSite site, GadgetModel model) { _ranch.NotifyLocalGadgetPlaced(site, model); }
        public void NotifyLocalGadgetRemoved(GadgetSite site) { _ranch.NotifyLocalGadgetRemoved(site); }
        public void NotifyLocalGadgetRotated(GadgetSite site) { _ranch.NotifyLocalGadgetRotated(site); }
        public void NotifyLocalFeederSpeed(SlimeFeeder feeder, SlimeFeeder.FeedSpeed speed) { _ranch.NotifyLocalFeederSpeed(feeder, speed); }
        public void NotifyLocalPlotReplaced(string plotId, LandPlot.Id typeId) { _ranch.NotifyLocalPlotReplaced(plotId, typeId); }
        public void NotifyLocalPlotUpgraded(string plotId, LandPlot.Upgrade upgrade) { _ranch.NotifyLocalPlotUpgraded(plotId, upgrade); }
        public void NotifyLocalCropPlanted(string plotId, Identifiable.Id cropId, bool isReplacement) { _ranch.NotifyLocalCropPlanted(plotId, cropId, isReplacement); }

        public void NotifyLocalKeysChanged(int delta) { _progress.NotifyLocalKeysChanged(delta); }
        public void NotifyLocalDoorStateChanged(string doorId, AccessDoor.State state) { _progress.NotifyLocalDoorStateChanged(doorId, state); }
        public void NotifyHostGordoEatenCount(string gordoId, int eatenCount) { _progress.NotifyHostGordoEatenCount(gordoId, eatenCount); }
        public void NotifyLocalTreasurePodOpened(string podId) { _progress.NotifyLocalTreasurePodOpened(podId); }
        public void NotifyLocalPuzzleSlotFilled(string slotId) { _progress.NotifyLocalPuzzleSlotFilled(slotId); }
        public void NotifyLocalGadgetsInventoryChanged() { _progress.NotifyLocalGadgetsInventoryChanged(); }
        public void NotifyLocalSwitchStateChanged(string switchId, SwitchHandler.State state, bool immediate) { _progress.NotifyLocalSwitchStateChanged(switchId, state, immediate); }
        public void NotifyLocalOasisLive(string oasisId) { _progress.NotifyLocalOasisLive(oasisId); }
        public void NotifyLocalFastForward(double until) { _progress.NotifyLocalFastForward(until); }
        public void NotifyHostExchangeChanged() { _progress.NotifyHostExchangeChanged(); }
        public void RequestSelectDailyOffer(string rancherId, bool isFirstOffer) { _progress.RequestSelectDailyOffer(rancherId, isFirstOffer); }

        public void HandleWorldPacket(PacketType type, int senderPeerId, PacketReader pr, byte[] rawPayload)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null) return;

            if (_saves.HandlePacket(type, pr, _actors, _profiles)) return;
            if (_actors.HandlePacket(type, senderPeerId, pr)) return;
            if (_glints.HandlePacket(type, senderPeerId, pr, _actors)) return;
            if (_ranch.HandlePacket(type, senderPeerId, pr, rawPayload, net)) return;
            if (_progress.HandlePacket(type, senderPeerId, pr, rawPayload, net)) return;
            if (_profiles.HandlePacket(type, senderPeerId, pr)) return;
        }
    }
}
