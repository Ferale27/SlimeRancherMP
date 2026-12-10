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
            public int PeerId;
            public byte[] Payload;
            public int SaveVersion;
            public int CompressedKb;
            public int RawKb;
        }

        private readonly List<ActorModel> _snapshotActorsBuffer = new List<ActorModel>(160);
        private readonly object _pendingSendLock = new object();
        private readonly Queue<PendingSaveSend> _pendingSends = new Queue<PendingSaveSend>();

        public void Reset()
        {
            lock (_pendingSendLock)
            {
                _pendingSends.Clear();
            }
        }

        public void Tick(NetworkManager net)
        {
            if (net == null || !SessionAuthority.IsLocalAuthority) return;
            while (true)
            {
                PendingSaveSend pending;
                lock (_pendingSendLock)
                {
                    if (_pendingSends.Count == 0) break;
                    pending = _pendingSends.Dequeue();
                }

                net.SendToPeer(pending.PeerId, PacketType.WorldSaveData, pending.Payload);
                Plugin.Log.LogInfo(string.Format(
                    "[SRMP] Partida enviada a peer #{0} (v{1}, {2} KB comprimido / {3} KB raw).",
                    pending.PeerId, pending.SaveVersion, pending.CompressedKb, pending.RawKb));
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

        public bool HandlePacket(PacketType type, PacketReader pr, ActorSyncModule actors)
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
            return false;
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
            using (MemoryStream inMs = new MemoryStream(compressed))
            using (GZipStream gz = new GZipStream(inMs, CompressionMode.Decompress))
            using (MemoryStream outMs = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = gz.Read(buf, 0, buf.Length)) > 0)
                {
                    outMs.Write(buf, 0, read);
                }
                return outMs.ToArray();
            }
        }
    }
}
