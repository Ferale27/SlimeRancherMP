using System;
using System.Collections.Generic;
using SlimeRancherMP.Game;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    public sealed class RemotePlayerInfo
    {
        public int PlayerId;
        public string Name;
        public Vector3 Position;
        public float Yaw;
        public float Pitch;
        public bool VacActive;
        public int RegionSetId;
        public int PingMs;
        public RemotePlayerAvatar Avatar;
    }

    public sealed class ChatEntry
    {
        public string Sender;
        public string Text;
        public float Timestamp;
        public bool IsSystem;
    }

    /// <summary>
    /// Coordinates session state, player roster, packet routing, ping, and chat.
    /// Runs on the Unity main thread via Update().
    /// </summary>
    public sealed class NetworkManager : MonoBehaviour
    {
        public static NetworkManager Instance { get; private set; }

        private readonly NetworkTransport _transport = new NetworkTransport();
        private readonly List<TransportEvent> _events = new List<TransportEvent>();
        private readonly Dictionary<int, RemotePlayerInfo> _players = new Dictionary<int, RemotePlayerInfo>();
        private readonly List<ChatEntry> _chatLog = new List<ChatEntry>();

        public NetworkRole Role { get { return _transport.Role; } }
        public bool IsConnectedOrHosting { get { return _transport.Role != NetworkRole.Offline; } }
        public int LocalPlayerId { get; private set; }
        public string StatusMessage { get; private set; }
        public int CurrentPingMs { get; private set; }

        private float _nextPingTime;
        private int _pingSeq;
        private double _pingSentRealtime;
        private bool _handshakeDone;

        public IEnumerable<RemotePlayerInfo> RemotePlayers { get { return _players.Values; } }
        public int PlayerCount { get { return IsConnectedOrHosting ? (1 + _players.Count) : 0; } }
        public List<ChatEntry> ChatLog { get { return _chatLog; } }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;
            StatusMessage = "Desconectado";
        }

        private void OnDestroy()
        {
            Shutdown();
            if (Instance == this) Instance = null;
        }

        public bool StartHost(int port)
        {
            Shutdown();
            string err;
            if (!_transport.StartHost(port, out err))
            {
                StatusMessage = "Error al crear host: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            LocalPlayerId = 1;
            _handshakeDone = true;
            CurrentPingMs = 0;
            StatusMessage = "Host activo en puerto " + port;
            AddSystemChat("Servidor iniciado en puerto " + port + ".");
            return true;
        }

        public bool Connect(string ip, int port)
        {
            Shutdown();
            string err;
            StatusMessage = "Conectando a " + ip + ":" + port + "...";
            if (!_transport.ConnectClient(ip, port, out err))
            {
                StatusMessage = "No se pudo conectar: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            _handshakeDone = false;
            StatusMessage = "Conectado, esperando handshake...";
            return true;
        }

        public void Shutdown()
        {
            _transport.Stop();
            ClearAllRemotePlayers();
            LocalPlayerId = 0;
            _handshakeDone = false;
            CurrentPingMs = 0;
            StatusMessage = "Desconectado";
            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.ResetSyncState();
            }
        }

        public void SendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            text = text.Trim();
            if (text.Length == 0) return;

            string sender = Plugin.Instance != null ? Plugin.Instance.PlayerName.Value : "Rancher";
            AddChat(sender, text, false);

            if (!IsConnectedOrHosting) return;

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(LocalPlayerId);
                pw.WriteString(sender);
                pw.WriteString(text);
                SendReliable(PacketType.ChatMessage, pw.ToArray(), -1);
            }
        }

        public void SendReliable(PacketType type, byte[] payload, int exceptPeerId)
        {
            if (_transport.Role == NetworkRole.Host)
            {
                _transport.Broadcast(type, payload, exceptPeerId);
            }
            else if (_transport.Role == NetworkRole.Client && _handshakeDone)
            {
                _transport.SendToServer(type, payload);
            }
        }

        public void SendToPeer(int peerId, PacketType type, byte[] payload)
        {
            if (_transport.Role == NetworkRole.Host)
            {
                _transport.SendToPeer(peerId, type, payload);
            }
        }

        private void Update()
        {
            if (!IsConnectedOrHosting) return;

            _transport.DrainEvents(_events);
            for (int i = 0; i < _events.Count; i++)
            {
                ProcessEvent(_events[i]);
            }

            if (_transport.Role == NetworkRole.Client && _handshakeDone && Time.realtimeSinceStartup >= _nextPingTime)
            {
                _nextPingTime = Time.realtimeSinceStartup + 2.0f;
                _pingSeq++;
                _pingSentRealtime = Time.realtimeSinceStartup;
                using (PacketWriter pw = new PacketWriter())
                {
                    pw.WriteInt32(_pingSeq);
                    _transport.SendToServer(PacketType.Ping, pw.ToArray());
                }
            }
        }

        private void ProcessEvent(TransportEvent ev)
        {
            switch (ev.Kind)
            {
                case TransportEvent.EventKind.ClientConnected:
                    SendHandshake();
                    break;

                case TransportEvent.EventKind.ClientDisconnected:
                    AddSystemChat(ev.Message ?? "Desconectado del servidor.");
                    Shutdown();
                    break;

                case TransportEvent.EventKind.PeerConnected:
                    Plugin.Log.LogInfo("[SRMP] Peer conectado (esperando handshake): " + ev.PeerId);
                    break;

                case TransportEvent.EventKind.PeerDisconnected:
                    HandlePeerDisconnected(ev.PeerId);
                    break;

                case TransportEvent.EventKind.PacketReceived:
                    if (ev.Packet != null)
                    {
                        HandlePacket(ev.Packet);
                    }
                    break;

                case TransportEvent.EventKind.Error:
                    AddSystemChat("Red: " + ev.Message);
                    Plugin.Log.LogWarning("[SRMP] " + ev.Message);
                    break;
            }
        }

        private void SendHandshake()
        {
            string name = Plugin.Instance != null ? Plugin.Instance.PlayerName.Value : "Rancher";
            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(NetPacket.ProtocolVersion);
                pw.WriteString(name);
                _transport.SendToServer(PacketType.Handshake, pw.ToArray());
            }
        }

        private void HandlePeerDisconnected(int peerId)
        {
            RemotePlayerInfo info;
            if (_players.TryGetValue(peerId, out info))
            {
                AddSystemChat(info.Name + " se desconecto.");
                RemoveRemotePlayer(peerId);

                using (PacketWriter pw = new PacketWriter())
                {
                    pw.WriteInt32(peerId);
                    _transport.Broadcast(PacketType.PlayerLeft, pw.ToArray(), peerId);
                }
            }
        }

        private void HandlePacket(NetPacket pkt)
        {
            using (PacketReader pr = new PacketReader(pkt.Payload))
            {
                switch (pkt.Type)
                {
                    case PacketType.Handshake:
                        HandleHandshakeServer(pkt.SenderPeerId, pr);
                        break;
                    case PacketType.HandshakeAck:
                        HandleHandshakeAckClient(pr);
                        break;
                    case PacketType.PlayerJoined:
                        HandlePlayerJoined(pr);
                        break;
                    case PacketType.PlayerLeft:
                        HandlePlayerLeft(pr);
                        break;
                    case PacketType.PlayerTransform:
                        HandlePlayerTransform(pkt.SenderPeerId, pr, pkt.Payload);
                        break;
                    case PacketType.ChatMessage:
                        HandleChatMessage(pkt.SenderPeerId, pr, pkt.Payload);
                        break;
                    case PacketType.Ping:
                        HandlePing(pkt.SenderPeerId, pr);
                        break;
                    case PacketType.Pong:
                        HandlePong(pr);
                        break;
                    case PacketType.WorldTimeSync:
                    case PacketType.CurrencySync:
                    case PacketType.ActorSpawned:
                    case PacketType.ActorStateBatch:
                    case PacketType.ActorDestroyed:
                    case PacketType.PlotReplaced:
                    case PacketType.PlotUpgraded:
                    case PacketType.ClientSpawnActorRequest:
                    case PacketType.ClientDestroyActorRequest:
                    case PacketType.WorldSnapshot:
                    case PacketType.ActorClaimOwnership:
                    case PacketType.ActorReleaseOwnership:
                    case PacketType.ActorClientUpdate:
                    case PacketType.WorldSaveData:
                    case PacketType.KeysSync:
                    case PacketType.DoorStateSync:
                    case PacketType.GordoSync:
                    case PacketType.TreasurePodOpened:
                    case PacketType.PuzzleSlotFilled:
                    case PacketType.PlortSold:
                    case PacketType.MarketSync:
                    case PacketType.SiloSync:
                    case PacketType.GadgetPlaced:
                    case PacketType.GadgetRemoved:
                    case PacketType.GadgetRotated:
                    case PacketType.GadgetsInventorySync:
                    case PacketType.SwitchStateSync:
                    case PacketType.OasisLiveSync:
                    case PacketType.FeederSpeedSync:
                    case PacketType.TimeFastForward:
                        if (WorldSyncController.Instance != null)
                        {
                            WorldSyncController.Instance.HandleWorldPacket(pkt.Type, pkt.SenderPeerId, pr, pkt.Payload);
                        }
                        break;
                }
            }
        }

        private void HandleHandshakeServer(int peerId, PacketReader pr)
        {
            if (_transport.Role != NetworkRole.Host) return;
            int version = pr.ReadInt32();
            string peerName = pr.ReadString();
            if (version != NetPacket.ProtocolVersion)
            {
                Plugin.Log.LogWarning("[SRMP] Version incompatible de peer " + peerId + ": " + version);
                return;
            }

            if (string.IsNullOrEmpty(peerName)) peerName = "Rancher " + peerId;

            Vector3 spawnPos = Vector3.zero;
            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                spawnPos = SceneContext.Instance.Player.transform.position;
            }

            RemotePlayerInfo newPlayer = AddOrUpdateRemotePlayer(peerId, peerName, spawnPos);
            AddSystemChat(newPlayer.Name + " se unio a la partida.");

            // Send HandshakeAck with assigned ID, host info, current players, and world snapshot basics
            string hostName = Plugin.Instance != null ? Plugin.Instance.PlayerName.Value : "Host";
            double worldTime = 0.0;
            int currency = 0;
            if (SceneContext.Instance != null)
            {
                if (SceneContext.Instance.TimeDirector != null)
                    worldTime = SceneContext.Instance.TimeDirector.WorldTime();
                if (SceneContext.Instance.PlayerState != null)
                    currency = SceneContext.Instance.PlayerState.GetCurrency();
            }

            using (PacketWriter pw = new PacketWriter())
            {
                pw.WriteInt32(peerId);
                pw.WriteDouble(worldTime);
                pw.WriteInt32(currency);
                pw.WriteInt32(1 + _players.Count - 1); // Host + other remote players
                pw.WriteInt32(LocalPlayerId);
                pw.WriteString(hostName);
                pw.WriteVector3(spawnPos);

                foreach (RemotePlayerInfo other in _players.Values)
                {
                    if (other.PlayerId == peerId) continue;
                    pw.WriteInt32(other.PlayerId);
                    pw.WriteString(other.Name);
                    pw.WriteVector3(other.Position);
                }

                _transport.SendToPeer(peerId, PacketType.HandshakeAck, pw.ToArray());
            }

            // Notify existing clients about new peer
            using (PacketWriter pwJoin = new PacketWriter())
            {
                pwJoin.WriteInt32(peerId);
                pwJoin.WriteString(peerName);
                pwJoin.WriteVector3(spawnPos);
                _transport.Broadcast(PacketType.PlayerJoined, pwJoin.ToArray(), peerId);
            }

            if (WorldSyncController.Instance != null)
            {
                if (WorldSyncController.IsInWorld())
                {
                    WorldSyncController.Instance.SendWorldSaveToPeer(peerId);
                }
                else
                {
                    AddSystemChat("Aviso: el Host aun esta en el menu principal.");
                }
            }
        }

        private void HandleHandshakeAckClient(PacketReader pr)
        {
            if (_transport.Role != NetworkRole.Client) return;
            LocalPlayerId = pr.ReadInt32();
            double worldTime = pr.ReadDouble();
            int currency = pr.ReadInt32();
            int count = pr.ReadInt32();

            for (int i = 0; i < count; i++)
            {
                int id = pr.ReadInt32();
                string name = pr.ReadString();
                Vector3 pos = pr.ReadVector3();
                AddOrUpdateRemotePlayer(id, name, pos);
            }

            _handshakeDone = true;
            StatusMessage = "Conectado (ID #" + LocalPlayerId + ")";
            AddSystemChat("Conectado al host como #" + LocalPlayerId + ".");

            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.ApplyInitialWorldState(worldTime, currency);
            }
        }

        private void HandlePlayerJoined(PacketReader pr)
        {
            int id = pr.ReadInt32();
            string name = pr.ReadString();
            Vector3 pos = pr.ReadVector3();
            if (id == LocalPlayerId) return;
            AddOrUpdateRemotePlayer(id, name, pos);
            AddSystemChat(name + " se unio.");
        }

        private void HandlePlayerLeft(PacketReader pr)
        {
            int id = pr.ReadInt32();
            RemotePlayerInfo info;
            if (_players.TryGetValue(id, out info))
            {
                AddSystemChat(info.Name + " salio.");
                RemoveRemotePlayer(id);
            }
        }

        private void HandlePlayerTransform(int senderPeerId, PacketReader pr, byte[] rawPayload)
        {
            int playerId = pr.ReadInt32();
            Vector3 pos = pr.ReadVector3();
            float yaw = pr.ReadSingle();
            float pitch = pr.ReadSingle();
            bool vacActive = pr.ReadBool();
            int regionSetId = pr.ReadInt32();

            if (playerId == LocalPlayerId) return;

            RemotePlayerInfo info = AddOrUpdateRemotePlayer(playerId, null, pos);
            info.Position = pos;
            info.Yaw = yaw;
            info.Pitch = pitch;
            info.VacActive = vacActive;
            info.RegionSetId = regionSetId;

            if (info.Avatar != null)
            {
                info.Avatar.ApplySnapshot(pos, yaw, pitch, vacActive);
            }

            if (_transport.Role == NetworkRole.Host)
            {
                _transport.Broadcast(PacketType.PlayerTransform, rawPayload, senderPeerId);
            }
        }

        private void HandleChatMessage(int senderPeerId, PacketReader pr, byte[] rawPayload)
        {
            int playerId = pr.ReadInt32();
            string sender = pr.ReadString();
            string text = pr.ReadString();

            if (playerId != LocalPlayerId)
            {
                AddChat(sender, text, false);
            }

            if (_transport.Role == NetworkRole.Host)
            {
                _transport.Broadcast(PacketType.ChatMessage, rawPayload, senderPeerId);
            }
        }

        private void HandlePing(int senderPeerId, PacketReader pr)
        {
            int seq = pr.ReadInt32();
            if (_transport.Role == NetworkRole.Host)
            {
                using (PacketWriter pw = new PacketWriter())
                {
                    pw.WriteInt32(seq);
                    _transport.SendToPeer(senderPeerId, PacketType.Pong, pw.ToArray());
                }
            }
        }

        private void HandlePong(PacketReader pr)
        {
            int seq = pr.ReadInt32();
            if (seq == _pingSeq)
            {
                double rttSec = Time.realtimeSinceStartup - _pingSentRealtime;
                CurrentPingMs = Math.Max(1, (int)(rttSec * 1000.0));
            }
        }

        private RemotePlayerInfo AddOrUpdateRemotePlayer(int playerId, string name, Vector3 pos)
        {
            RemotePlayerInfo info;
            if (!_players.TryGetValue(playerId, out info))
            {
                info = new RemotePlayerInfo
                {
                    PlayerId = playerId,
                    Name = string.IsNullOrEmpty(name) ? ("Rancher " + playerId) : name,
                    Position = pos
                };
                _players[playerId] = info;
            }
            else if (!string.IsNullOrEmpty(name))
            {
                info.Name = name;
            }

            EnsureAvatar(info);
            return info;
        }

        public void EnsureAllAvatars()
        {
            foreach (RemotePlayerInfo info in _players.Values)
            {
                EnsureAvatar(info);
            }
        }

        private void EnsureAvatar(RemotePlayerInfo info)
        {
            if (Levels.isSpecial() || SceneContext.Instance == null || SceneContext.Instance.Player == null)
            {
                return;
            }

            if (info.Avatar == null)
            {
                info.Avatar = RemotePlayerAvatar.Create(info.PlayerId, info.Name, info.Position);
            }
            else
            {
                info.Avatar.SetName(info.Name);
            }
        }

        private void RemoveRemotePlayer(int playerId)
        {
            RemotePlayerInfo info;
            if (_players.TryGetValue(playerId, out info))
            {
                if (info.Avatar != null)
                {
                    Destroy(info.Avatar.gameObject);
                    info.Avatar = null;
                }
                _players.Remove(playerId);
            }
        }

        private void ClearAllRemotePlayers()
        {
            foreach (RemotePlayerInfo info in _players.Values)
            {
                if (info.Avatar != null)
                {
                    Destroy(info.Avatar.gameObject);
                }
            }
            _players.Clear();
        }

        public void AddSystemChat(string text)
        {
            AddChat("Sistema", text, true);
        }

        private void AddChat(string sender, string text, bool isSystem)
        {
            _chatLog.Add(new ChatEntry
            {
                Sender = sender,
                Text = text,
                Timestamp = Time.realtimeSinceStartup,
                IsSystem = isSystem
            });
            if (_chatLog.Count > 50)
            {
                _chatLog.RemoveAt(0);
            }
        }
    }
}
