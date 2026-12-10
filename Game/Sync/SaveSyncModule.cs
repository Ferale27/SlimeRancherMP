using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using MonomiPark.SlimeRancher;
using MonomiPark.SlimeRancher.DataModel;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Core;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game.Sync
{
    /// <summary>
    /// Handles full SavedGame serialization, background-thread GZip compression,
    /// SaveVersion tracking, and fallback WorldSnapshot replication.
    /// </summary>
    public sealed class SaveSyncModule
    {
        private struct PendingSaveSend
        {
            public int PeerId; // -1 = broadcast WorldReplicaSync; >= 0 = unicast WorldSaveData
            public PacketType PacketKind;
            public byte[] Payload;
            public int SaveVersion;
            public int CompressedKb;
            public int RawKb;
        }

        private const float PeriodicReplicaIntervalSeconds = 90f;

        private readonly List<ActorModel> _snapshotActorsBuffer = new List<ActorModel>(160);
        private readonly object _pendingSendLock = new object();
        private static readonly object _replicaDiskLock = new object();
        private readonly Queue<PendingSaveSend> _pendingSends = new Queue<PendingSaveSend>();
        private byte[] _pendingImportedSrmp;
        private float _nextReplicaBroadcastTime;
        private bool _replicaJobRunning;
        private int _sessionGeneration;

        public int LastReplicatedSaveVersion { get; private set; }

        public void Reset()
        {
            lock (_pendingSendLock)
            {
                _sessionGeneration++;
                _pendingSends.Clear();
                _pendingImportedSrmp = null;
                _replicaJobRunning = false;
            }
            _nextReplicaBroadcastTime = 0f;
            LastReplicatedSaveVersion = 0;
        }

        public void Tick(NetworkManager net, PlayerProfileModule profiles)
        {
            if (net == null) return;

            byte[] importedSrmp = null;
            lock (_pendingSendLock)
            {
                if (_pendingImportedSrmp != null)
                {
                    importedSrmp = _pendingImportedSrmp;
                    _pendingImportedSrmp = null;
                }
            }
            if (importedSrmp != null && profiles != null)
            {
                profiles.ImportSidecarBytes(importedSrmp);
            }

            // Poll async cloud sync completion on main thread
            CloudSyncClient.CloudResult cloudRes = CloudSyncClient.DequeueResult();
            if (cloudRes != null)
            {
                HandleCloudResult(net, profiles, cloudRes);
            }

            if (!SessionAuthority.IsLocalAuthority) return;

            while (true)
            {
                PendingSaveSend pending;
                lock (_pendingSendLock)
                {
                    if (_pendingSends.Count == 0) break;
                    pending = _pendingSends.Dequeue();
                }

                if (pending.PeerId < 0)
                {
                    net.SendReliable(pending.PacketKind, pending.Payload, -1);
                    Plugin.Log.LogInfo(string.Format(
                        "[SRMP] Replica P2P enviada (v{0}, {1} KB comprimido / {2} KB raw).",
                        pending.SaveVersion, pending.CompressedKb, pending.RawKb));
                }
                else
                {
                    net.SendToPeer(pending.PeerId, pending.PacketKind, pending.Payload);
                    Plugin.Log.LogInfo(string.Format(
                        "[SRMP] Partida enviada a peer #{0} (v{1}, {2} KB comprimido / {3} KB raw).",
                        pending.PeerId, pending.SaveVersion, pending.CompressedKb, pending.RawKb));
                }
            }

            float now = Time.realtimeSinceStartup;
            if (_nextReplicaBroadcastTime <= 0f)
            {
                _nextReplicaBroadcastTime = now + PeriodicReplicaIntervalSeconds;
            }
            else if (now >= _nextReplicaBroadcastTime && net.PlayerCount > 1 && WorldSyncController.IsInWorld())
            {
                _nextReplicaBroadcastTime = now + PeriodicReplicaIntervalSeconds;
                BroadcastWorldReplicaAsync(profiles, false);
            }
        }

        private void HandleCloudResult(NetworkManager net, PlayerProfileModule profiles, CloudSyncClient.CloudResult res)
        {
            if (res.IsUpload)
            {
                if (res.Success && SessionIdentity.CurrentWorld != null)
                {
                    SessionIdentity.CurrentWorld.BaseCloudVersion = res.RemoteVersion;
                    if (WorldSyncController.Instance != null)
                    {
                        WorldSyncController.Instance.SaveHostSidecarNow();
                    }
                    net.AddSystemChat("Nube actualizada a v" + res.RemoteVersion + ".");
                }
                else if (res.Conflict)
                {
                    net.AddSystemChat("CONFLICTO en nube: version remota v" + res.RemoteVersion + ". Descarga antes de sobrescribir.");
                }
                else
                {
                    Plugin.Log.LogWarning("[SRMP] " + res.Message);
                }
            }
            else if (res.Success && res.SavGzBytes != null && res.SavGzBytes.Length > 0)
            {
                try
                {
                    byte[] rawSav = DecompressBytes(res.SavGzBytes);
                    byte[] rawSrmp = (res.SrmpGzBytes != null && res.SrmpGzBytes.Length > 0) ? DecompressBytes(res.SrmpGzBytes) : null;
                    WorldMetadata meta = SessionIdentity.CurrentWorld;
                    if (rawSrmp != null && profiles != null)
                    {
                        WorldMetadata imported = profiles.ImportSidecarBytes(rawSrmp);
                        if (imported != null)
                        {
                            imported.BaseCloudVersion = res.RemoteVersion;
                            imported.SaveVersion = Math.Max(imported.SaveVersion, res.RemoteVersion);
                            SessionAuthority.UpdateWorldMetadata(imported);
                            meta = imported;
                        }
                    }
                    else if (meta != null)
                    {
                        meta.BaseCloudVersion = res.RemoteVersion;
                        meta.SaveVersion = Math.Max(meta.SaveVersion, res.RemoteVersion);
                    }

                    if (meta != null)
                    {
                        WriteReplicaToDiskAsync(meta.WorldUUID, rawSav, rawSrmp);
                        // Also persist the downloaded sidecar under the local bound slot name so OnLocalGameLoaded
                        // finds the remote LastHostPlayerUuid & profiles instead of overwriting with stale local disk data.
                        if (rawSrmp != null && rawSrmp.Length > 0 && !string.IsNullOrEmpty(meta.ShortWorldId))
                        {
                            WriteSlotSidecarRaw("SRMP_" + meta.ShortWorldId, rawSrmp);
                        }
                    }

                    WorldSyncController.SetPendingRemoteSave(rawSav);
                    net.AddSystemChat("Mundo descargado de la nube (v" + res.RemoteVersion + "). Cargando...");
                    if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null)
                    {
                        GameContext.Instance.AutoSaveDirector.BeginLoad(
                            WorldSyncController.RemoteGameName,
                            WorldSyncController.RemoteSaveName,
                            delegate ()
                            {
                                net.AddSystemChat("Error al cargar el mundo descargado de la nube.");
                            });
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[SRMP] Error aplicando mundo de nube: " + ex.Message);
                }
            }
            else if (!string.IsNullOrEmpty(res.Message))
            {
                net.AddSystemChat(res.Message);
            }
        }

        public void BroadcastWorldReplicaAsync(PlayerProfileModule profiles, bool alsoUploadCloud)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || !WorldSyncController.IsInWorld()) return;
            if (GameContext.Instance == null || GameContext.Instance.AutoSaveDirector == null) return;
            SavedGame sg = GameContext.Instance.AutoSaveDirector.SavedGame;
            if (sg == null) return;

            int jobGen;
            lock (_pendingSendLock)
            {
                if (_replicaJobRunning) return;
                _replicaJobRunning = true;
                jobGen = _sessionGeneration;
            }

            try
            {
                WorldMetadata meta = SessionIdentity.CurrentWorld ?? new WorldMetadata();
                meta.SaveVersion++;
                meta.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;

                // Pull() must run on Unity main thread; GZip and network framing run on ThreadPool
                sg.Pull(SceneContext.Instance.GameModel);
                byte[] rawSav;
                using (MemoryStream ms = new MemoryStream())
                {
                    sg.Save(ms);
                    rawSav = ms.ToArray();
                }

                byte[] rawSrmp = profiles != null ? profiles.SerializeSidecarBytes(meta) : new byte[0];

                string worldUuid = meta.WorldUUID ?? string.Empty;
                string worldToken = meta.WorldToken ?? string.Empty;
                int saveVersion = meta.SaveVersion;
                int baseCloudVersion = meta.BaseCloudVersion;
                bool cloudEnabled = meta.CloudSyncEnabled;
                string lastHostUuid = meta.LastHostPlayerUuid ?? string.Empty;
                bool shouldBroadcast = net.PlayerCount > 1;
                string cloudUrl = (Plugin.Instance != null) ? Plugin.Instance.CloudSyncUrl.Value : string.Empty;
                bool triggerCloud = (alsoUploadCloud || cloudEnabled) && !string.IsNullOrEmpty(cloudUrl);

                WorldMetadata cloudMetaSnap = new WorldMetadata
                {
                    WorldUUID = worldUuid,
                    WorldToken = worldToken,
                    SaveVersion = saveVersion,
                    BaseCloudVersion = baseCloudVersion,
                    CloudSyncEnabled = cloudEnabled,
                    LastHostPlayerUuid = lastHostUuid
                };

                ThreadPool.QueueUserWorkItem(delegate (object state)
                {
                    try
                    {
                        byte[] savGz = CompressBytes(rawSav);
                        byte[] srmpGz = rawSrmp.Length > 0 ? CompressBytes(rawSrmp) : new byte[0];

                        if (shouldBroadcast)
                        {
                            byte[] payload;
                            using (PacketWriter pw = PacketWriter.Rent())
                            {
                                pw.WriteString(worldUuid);
                                pw.WriteString(worldToken);
                                pw.WriteInt32(saveVersion);
                                pw.WriteInt32(baseCloudVersion);
                                pw.WriteBool(cloudEnabled);
                                pw.WriteString(lastHostUuid);
                                pw.WriteBytes(savGz);
                                pw.WriteBytes(srmpGz);
                                payload = pw.ToArray();
                            }

                            lock (_pendingSendLock)
                            {
                                if (_sessionGeneration == jobGen)
                                {
                                    _pendingSends.Enqueue(new PendingSaveSend
                                    {
                                        PeerId = -1,
                                        PacketKind = PacketType.WorldReplicaSync,
                                        Payload = payload,
                                        SaveVersion = saveVersion,
                                        CompressedKb = (savGz.Length + srmpGz.Length) / 1024,
                                        RawKb = (rawSav.Length + rawSrmp.Length) / 1024
                                    });
                                }
                            }
                        }

                        if (triggerCloud)
                        {
                            CloudSyncClient.UploadWorldAsync(cloudUrl, cloudMetaSnap, savGz, srmpGz);
                        }
                    }
                    catch (Exception bgEx)
                    {
                        Plugin.Log.LogWarning("[SRMP] Error preparando replica P2P/nube: " + bgEx.Message);
                    }
                    finally
                    {
                        lock (_pendingSendLock)
                        {
                            if (_sessionGeneration == jobGen)
                            {
                                _replicaJobRunning = false;
                            }
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                lock (_pendingSendLock) { _replicaJobRunning = false; }
                Plugin.Log.LogWarning("[SRMP] Error en Pull() para replica P2P: " + ex.Message);
            }
        }

        public void SendWorldSaveToPeer(int peerId, ActorSyncModule actors)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || !WorldSyncController.IsInWorld()) return;
            if (GameContext.Instance == null || GameContext.Instance.AutoSaveDirector == null) return;

            SavedGame sg = GameContext.Instance.AutoSaveDirector.SavedGame;
            if (sg == null)
            {
                SendWorldSnapshotToPeer(peerId, actors);
                return;
            }

            try
            {
                actors.RebuildHostActorCacheIfEmpty();
                sg.Pull(SceneContext.Instance.GameModel);

                byte[] rawBytes;
                using (MemoryStream ms = new MemoryStream())
                {
                    sg.Save(ms);
                    rawBytes = ms.ToArray();
                }

                WorldMetadata meta = SessionIdentity.CurrentWorld ?? new WorldMetadata();
                string worldUuid = meta.WorldUUID;
                int saveVersion = meta.SaveVersion;

                // Offload GZip compression onto worker thread, then marshal transport send back to Unity main thread
                ThreadPool.QueueUserWorkItem(delegate (object state)
                {
                    try
                    {
                        byte[] compressed = CompressBytes(rawBytes);
                        byte[] payload;
                        using (PacketWriter pw = PacketWriter.Rent())
                        {
                            pw.WriteString(worldUuid);
                            pw.WriteInt32(saveVersion);
                            pw.WriteBytes(compressed);
                            payload = pw.ToArray();
                        }
                        lock (_pendingSendLock)
                        {
                            _pendingSends.Enqueue(new PendingSaveSend
                            {
                                PeerId = peerId,
                                PacketKind = PacketType.WorldSaveData,
                                Payload = payload,
                                SaveVersion = saveVersion,
                                CompressedKb = compressed.Length / 1024,
                                RawKb = rawBytes.Length / 1024
                            });
                        }
                    }
                    catch (Exception bgEx)
                    {
                        Plugin.Log.LogWarning("[SRMP] Error comprimiendo WorldSaveData en segundo plano: " + bgEx.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error serializando SavedGame, usando fallback WorldSnapshot: " + ex.Message);
                SendWorldSnapshotToPeer(peerId, actors);
            }
        }

        public void SendWorldSnapshotToPeer(int peerId, ActorSyncModule actors)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || !WorldSyncController.IsInWorld()) return;

            actors.RebuildHostActorCacheIfEmpty();

            using (PacketWriter pw = PacketWriter.Rent())
            {
                double wt = SceneContext.Instance.TimeDirector != null ? SceneContext.Instance.TimeDirector.WorldTime() : 0.0;
                int currency = SceneContext.Instance.PlayerState != null ? SceneContext.Instance.PlayerState.GetCurrency() : 0;
                pw.WriteDouble(wt);
                pw.WriteInt32(currency);

                Dictionary<string, LandPlotModel> plots = SceneContext.Instance.GameModel.AllLandPlots();
                List<KeyValuePair<string, LandPlotModel>> nonEmptyPlots = new List<KeyValuePair<string, LandPlotModel>>();
                if (plots != null)
                {
                    foreach (KeyValuePair<string, LandPlotModel> kv in plots)
                    {
                        if (kv.Value != null && kv.Value.typeId != LandPlot.Id.NONE && kv.Value.typeId != LandPlot.Id.EMPTY)
                        {
                            nonEmptyPlots.Add(kv);
                        }
                    }
                }

                pw.WriteInt32(nonEmptyPlots.Count);
                for (int i = 0; i < nonEmptyPlots.Count; i++)
                {
                    string plotId = nonEmptyPlots[i].Key;
                    LandPlotModel pm = nonEmptyPlots[i].Value;
                    pw.WriteString(plotId);
                    pw.WriteInt32((int)pm.typeId);
                    int upCount = pm.upgrades != null ? pm.upgrades.Count : 0;
                    pw.WriteInt32(upCount);
                    if (pm.upgrades != null)
                    {
                        foreach (LandPlot.Upgrade up in pm.upgrades)
                        {
                            pw.WriteInt32((int)up);
                        }
                    }
                }

                actors.FillSortedNearbyActors(net, SessionIdentity.WorldInstanceId, 100f * 100f, 150, _snapshotActorsBuffer);
                pw.WriteInt32(_snapshotActorsBuffer.Count);
                for (int i = 0; i < _snapshotActorsBuffer.Count; i++)
                {
                    ActorModel am = _snapshotActorsBuffer[i];
                    pw.WriteInt64(am.actorId);
                    pw.WriteInt32((int)am.ident);
                    pw.WriteInt32((int)am.currRegionSetId);
                    pw.WriteVector3(am.GetPos());
                    pw.WriteQuaternion(am.GetRot());
                }

                net.SendToPeer(peerId, PacketType.WorldSnapshot, pw.ToArray());
            }
        }

        public bool HandlePacket(PacketType type, PacketReader pr, ActorSyncModule actors, PlayerProfileModule profiles)
        {
            if (type == PacketType.WorldSaveData)
            {
                if (SessionAuthority.IsClientMode)
                {
                    ApplyWorldSaveData(pr, actors);
                }
                return true;
            }
            if (type == PacketType.WorldSnapshot)
            {
                if (SessionAuthority.IsClientMode)
                {
                    ApplyWorldSnapshot(pr, actors);
                }
                return true;
            }
            if (type == PacketType.WorldReplicaSync)
            {
                if (SessionAuthority.IsClientMode)
                {
                    ApplyWorldReplicaSync(pr, profiles);
                }
                return true;
            }
            return false;
        }

        private void ApplyWorldReplicaSync(PacketReader pr, PlayerProfileModule profiles)
        {
            string worldUuid = pr.ReadString();
            string worldToken = pr.ReadString();
            int saveVersion = pr.ReadInt32();
            int baseCloudVersion = pr.ReadInt32();
            bool cloudEnabled = pr.ReadBool();
            string lastHostUuid = pr.ReadString();
            byte[] savGz = pr.ReadBytes();
            byte[] srmpGz = pr.ReadBytes();

            if (string.IsNullOrEmpty(worldUuid) || savGz == null || savGz.Length == 0) return;

            WorldMetadata meta = SessionIdentity.CurrentWorld ?? new WorldMetadata();
            meta.WorldUUID = worldUuid;
            if (!string.IsNullOrEmpty(worldToken)) meta.WorldToken = worldToken;
            if (saveVersion > meta.SaveVersion) meta.SaveVersion = saveVersion;
            meta.BaseCloudVersion = baseCloudVersion;
            meta.CloudSyncEnabled = cloudEnabled;
            meta.LastHostPlayerUuid = lastHostUuid;
            SessionIdentity.CurrentWorld = meta;
            LastReplicatedSaveVersion = saveVersion;

            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                try
                {
                    byte[] rawSav = DecompressBytes(savGz);
                    byte[] rawSrmp = (srmpGz != null && srmpGz.Length > 0) ? DecompressBytes(srmpGz) : null;
                    if (rawSrmp != null)
                    {
                        lock (_pendingSendLock)
                        {
                            _pendingImportedSrmp = rawSrmp;
                        }
                    }
                    WriteReplicaToDiskInternal(worldUuid, rawSav, rawSrmp);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[SRMP] Error guardando replica local P2P: " + ex.Message);
                }
            });
        }

        private static void WriteReplicaToDiskAsync(string worldUuid, byte[] rawSav, byte[] rawSrmp)
        {
            if (string.IsNullOrEmpty(worldUuid) || rawSav == null || rawSav.Length == 0) return;
            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                try
                {
                    WriteReplicaToDiskInternal(worldUuid, rawSav, rawSrmp);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[SRMP] Error escribiendo replica en disco: " + ex.Message);
                }
            });
        }

        private static void WriteSlotSidecarRaw(string saveKey, byte[] rawSrmp)
        {
            if (string.IsNullOrEmpty(saveKey) || rawSrmp == null || rawSrmp.Length == 0) return;
            lock (_replicaDiskLock)
            {
                try
                {
                    string dir = Path.Combine(BepInEx.Paths.ConfigPath, "SlimeRancherMP_Worlds");
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string safe = saveKey;
                    char[] invalid = Path.GetInvalidFileNameChars();
                    for (int i = 0; i < invalid.Length; i++) safe = safe.Replace(invalid[i], '_');
                    WriteFileAtomic(Path.Combine(dir, safe + ".srmp"), rawSrmp);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[SRMP] Error guardando sidecar descargado en slot local: " + ex.Message);
                }
            }
        }

        private static void WriteFileAtomic(string targetPath, byte[] bytes)
        {
            string tmpPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmpPath, bytes);
            if (File.Exists(targetPath))
            {
                File.Replace(tmpPath, targetPath, null);
            }
            else
            {
                File.Move(tmpPath, targetPath);
            }
        }

        private static void WriteReplicaToDiskInternal(string worldUuid, byte[] rawSav, byte[] rawSrmp)
        {
            if (string.IsNullOrEmpty(worldUuid)) return;
            lock (_replicaDiskLock)
            {
                string dir = Path.Combine(Path.Combine(BepInEx.Paths.ConfigPath, "SlimeRancherMP_Worlds"), "Replicas");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string safeId = worldUuid;
                char[] invalid = Path.GetInvalidFileNameChars();
                for (int i = 0; i < invalid.Length; i++) safeId = safeId.Replace(invalid[i], '_');

                if (rawSav != null && rawSav.Length > 0)
                {
                    WriteFileAtomic(Path.Combine(dir, safeId + ".sav"), rawSav);
                }
                if (rawSrmp != null && rawSrmp.Length > 0)
                {
                    WriteFileAtomic(Path.Combine(dir, safeId + ".srmp"), rawSrmp);
                }
            }
        }

        private static void ApplyWorldSaveData(PacketReader pr, ActorSyncModule actors)
        {
            if (GameContext.Instance == null || GameContext.Instance.AutoSaveDirector == null) return;
            string worldUuid = pr.ReadString();
            int saveVersion = pr.ReadInt32();
            byte[] compressed = pr.ReadBytes();
            if (compressed == null || compressed.Length == 0) return;

            try
            {
                byte[] rawBytes = DecompressBytes(compressed);
                WorldSyncController.SetPendingRemoteSave(rawBytes);
                actors.ClearClientActorsMap();

                if (SessionIdentity.CurrentWorld != null)
                {
                    if (!string.IsNullOrEmpty(worldUuid)) SessionIdentity.CurrentWorld.WorldUUID = worldUuid;
                    SessionIdentity.CurrentWorld.SaveVersion = saveVersion;
                }

                NetworkManager net = NetworkManager.Instance;
                if (net != null)
                {
                    net.AddSystemChat(string.Format("Cargando mundo v{0} ({1} KB)...", saveVersion, rawBytes.Length / 1024));
                }

                Plugin.Log.LogInfo(string.Format("[SRMP] WorldSaveData recibido (v{0}, {1} KB raw). Iniciando BeginLoad...", saveVersion, rawBytes.Length / 1024));
                GameContext.Instance.AutoSaveDirector.BeginLoad(
                    WorldSyncController.RemoteGameName,
                    WorldSyncController.RemoteSaveName,
                    delegate ()
                    {
                        Plugin.Log.LogError("[SRMP] Error cargando partida remota del Host.");
                        if (NetworkManager.Instance != null)
                        {
                            NetworkManager.Instance.AddSystemChat("Error al cargar el mundo del Host.");
                        }
                    });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SRMP] Fallo al descomprimir/cargar WorldSaveData: " + ex.Message);
            }
        }

        private static void ApplyWorldSnapshot(PacketReader pr, ActorSyncModule actors)
        {
            if (!WorldSyncController.IsInWorld()) return;

            double wt = pr.ReadDouble();
            int currency = pr.ReadInt32();
            WorldSyncController.Instance.ApplyInitialWorldState(wt, currency);

            int plotCount = pr.ReadInt32();
            if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
            {
                for (int i = 0; i < plotCount; i++)
                {
                    string plotId = pr.ReadString();
                    LandPlot.Id plotType = (LandPlot.Id)pr.ReadInt32();
                    RanchModule.ApplyRemotePlotReplaced(SessionIdentity.WorldInstanceId, plotId, plotType);

                    int upCount = pr.ReadInt32();
                    for (int u = 0; u < upCount; u++)
                    {
                        LandPlot.Upgrade up = (LandPlot.Upgrade)pr.ReadInt32();
                        RanchModule.ApplyRemotePlotUpgraded(SessionIdentity.WorldInstanceId, plotId, up);
                    }
                }
            }
            else
            {
                for (int i = 0; i < plotCount; i++)
                {
                    pr.ReadString();
                    pr.ReadInt32();
                    int upCount = pr.ReadInt32();
                    for (int u = 0; u < upCount; u++) pr.ReadInt32();
                }
            }

            int actorCount = pr.ReadInt32();
            if (Plugin.Instance != null && Plugin.Instance.SyncActors.Value)
            {
                actors.ClearLocalSyncableActors();
                for (int i = 0; i < actorCount; i++)
                {
                    long hostActorId = pr.ReadInt64();
                    Identifiable.Id ident = (Identifiable.Id)pr.ReadInt32();
                    RegionRegistry.RegionSetId reg = (RegionRegistry.RegionSetId)pr.ReadInt32();
                    Vector3 pos = pr.ReadVector3();
                    Quaternion rot = pr.ReadQuaternion();
                    actors.EnsurePuppetActor(hostActorId, ident, reg, pos, rot);
                }
                Plugin.Log.LogInfo("[SRMP] WorldSnapshot aplicado: " + plotCount + " parcelas, " + actorCount + " actores.");
            }
        }

        private static byte[] CompressBytes(byte[] raw)
        {
            using (MemoryStream outMs = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(outMs, CompressionMode.Compress, true))
                {
                    gz.Write(raw, 0, raw.Length);
                }
                return outMs.ToArray();
            }
        }

        private static byte[] DecompressBytes(byte[] compressed)
        {
            const int MaxDecompressedBytes = 32 * 1024 * 1024;
            using (MemoryStream inMs = new MemoryStream(compressed))
            using (GZipStream gz = new GZipStream(inMs, CompressionMode.Decompress))
            using (MemoryStream outMs = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = gz.Read(buf, 0, buf.Length)) > 0)
                {
                    outMs.Write(buf, 0, read);
                    if (outMs.Length > MaxDecompressedBytes)
                    {
                        throw new InvalidDataException("Compressed payload exceeds 32 MB safety limit.");
                    }
                }
                return outMs.ToArray();
            }
        }
    }
}
