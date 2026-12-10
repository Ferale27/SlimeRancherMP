using System;
using System.Collections.Generic;
using SlimeRancherMP.Core;
using SlimeRancherMP.Game;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    public sealed class RemotePlayerInfo
    {
        public int PlayerId;
        public string PlayerUuid;
        public int JoinSeq;
        public string Name;
        public string InstanceId;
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

    public enum TransportBackend
    {
        UdpLiteNetLib = 0,
        TcpLan = 1,
        SteamP2P = 2,
        EosP2P = 3
    }

    /// <summary>
    /// Coordinates session state, player roster, packet routing, ping, and chat.
    /// Decouples transport role from SessionAuthority and persistent PlayerUUID/WorldUUID.
    /// </summary>
    public sealed class NetworkManager : MonoBehaviour
    {
        public static NetworkManager Instance { get; private set; }

        private readonly LiteNetLibTransport _udpTransport = new LiteNetLibTransport();
        private readonly NetworkTransport _tcpTransport = new NetworkTransport();
        private readonly SteamTransport _steamTransport = new SteamTransport();
        private readonly EosTransport _eosTransport = new EosTransport();
        private ITransport _transport;
        private readonly List<TransportEvent> _events = new List<TransportEvent>();
        private readonly Dictionary<int, RemotePlayerInfo> _players = new Dictionary<int, RemotePlayerInfo>();
        private readonly List<ChatEntry> _chatLog = new List<ChatEntry>();

        public NetworkRole Role { get { return _transport != null ? _transport.Role : NetworkRole.Offline; } }
        public bool IsConnectedOrHosting { get { return _transport != null && _transport.Role != NetworkRole.Offline; } }
        public TransportBackend ActiveBackend { get; private set; }
        public bool IsSteamSession { get { return _transport == _steamTransport && IsConnectedOrHosting; } }
        public bool IsEosSession { get { return _transport == _eosTransport && IsConnectedOrHosting; } }
        public bool IsServerlessP2PSession { get { return _transport == _udpTransport && _udpTransport.IsServerlessP2PMode && IsConnectedOrHosting; } }
        public string LocalP2PCode { get { return _transport == _udpTransport ? (_udpTransport.LocalP2PCode ?? "") : ""; } }
        public string LocalP2PDiagnosis { get { return _transport == _udpTransport ? (_udpTransport.LocalP2PDiagnosis ?? "") : ""; } }
        public bool CanOpenSteamInviteOverlay { get { return _transport == _steamTransport && IsConnectedOrHosting && _steamTransport.CurrentLobbyRawId != 0UL; } }
        public string ActiveRoomCode
        {
            get
            {
                if (_transport == _eosTransport) return _eosTransport.RoomCode ?? "";
                if (_transport == _steamTransport) return _steamTransport.LobbyCode ?? "";
                if (_transport == _udpTransport) return _udpTransport.RoomCode ?? "";
                return "";
            }
        }
        public string TransportSummary
        {
            get
            {
                if (_transport == _eosTransport) return _eosTransport.ConnectionSummary;
                if (_transport == _steamTransport) return _steamTransport.ConnectionSummary;
                if (_transport == _udpTransport) return _udpTransport.ConnectionSummary;
                return "TCP LAN";
            }
        }
        public int LocalPlayerId { get; private set; }
        public string StatusMessage { get; private set; }
        public int CurrentPingMs { get; private set; }

        private float _nextPingTime;
        private int _pingSeq;
        private double _pingSentRealtime;
        private bool _handshakeDone;
        private string _lastHostIp;
        private int _lastHostPort;
        private bool _lastWasOnlineRoom;
        private bool _lastWasSteamLobby;
        private bool _lastWasEosLobby;
        private ulong _lastSteamLobbyId;
        private string _lastEosRoomCode;
        private string _lastRelayHost;
        private int _lastRelayPort;
        private string _lastRoomCode;
        private string _sessionClientUuid;
        private bool _awaitingHostMigration;
        private float _migrationDeadline;
        private bool _isHotMigrationReconnect;
        private float _pendingTransferShutdownAt = -1f;
        private readonly Dictionary<int, float> _pendingPeerDisconnects = new Dictionary<int, float>();
        private readonly List<int> _pendingDisconnectScratch = new List<int>(8);

        public IEnumerable<RemotePlayerInfo> RemotePlayers { get { return _players.Values; } }
        public int PlayerCount { get { return IsConnectedOrHosting ? (1 + _players.Count) : 0; } }
        public List<ChatEntry> ChatLog { get { return _chatLog; } }
        public bool IsMigratingHost { get { return _awaitingHostMigration; } }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;
            string modeCfg = Plugin.Instance != null ? Plugin.Instance.TransportMode.Value : "EOS";
            if (string.Equals(modeCfg, "TCP", StringComparison.OrdinalIgnoreCase))
            {
                ActiveBackend = TransportBackend.TcpLan;
                _transport = _tcpTransport;
            }
            else if (string.Equals(modeCfg, "UDP", StringComparison.OrdinalIgnoreCase))
            {
                ActiveBackend = TransportBackend.UdpLiteNetLib;
                _transport = _udpTransport;
            }
            else if (string.Equals(modeCfg, "STEAM", StringComparison.OrdinalIgnoreCase))
            {
                ActiveBackend = TransportBackend.SteamP2P;
                _transport = _steamTransport;
            }
            else
            {
                ActiveBackend = TransportBackend.EosP2P;
                _transport = _eosTransport;
            }
            StatusMessage = "Desconectado";
        }

        public void SetPreferredBackend(TransportBackend backend)
        {
            if (IsConnectedOrHosting) return;
            ActiveBackend = backend;
            if (backend == TransportBackend.TcpLan) _transport = _tcpTransport;
            else if (backend == TransportBackend.SteamP2P) _transport = _steamTransport;
            else if (backend == TransportBackend.EosP2P) _transport = _eosTransport;
            else _transport = _udpTransport;
        }

        public bool OpenSteamInviteOverlay()
        {
            return _steamTransport.OpenInviteOverlay();
        }

        private WorldMetadata PrepareHostSessionMetadata()
        {
            string hostName = Plugin.Instance != null ? Plugin.Instance.EffectivePlayerName : "Host";
            WorldMetadata meta = null;
            if (WorldSyncController.Instance != null)
            {
                meta = WorldSyncController.Instance.LoadHostSidecarForCurrentSave();
                if (meta != null && WorldSyncController.IsInWorld())
                {
                    WorldSyncController.Instance.ApplyHostProfileIfSwitched(meta);
                }
            }
            if (meta == null)
            {
                bool cloudEnabled = Plugin.Instance != null && Plugin.Instance.CloudSyncDefaultEnabled.Value;
                meta = WorldMetadata.CreateNew(cloudEnabled);
            }
            meta.LastHostPlayerUuid = SessionIdentity.LocalPlayerUuid;
            SessionAuthority.BeginAsHost(meta, hostName);
            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.SaveHostSidecarNow();
            }
            return meta;
        }

        private void OnDestroy()
        {
            Shutdown();
            _eosTransport.ReleasePlatform();
            if (Instance == this) Instance = null;
        }

        public bool StartHost(int port)
        {
            Shutdown();
            if (ActiveBackend == TransportBackend.SteamP2P || ActiveBackend == TransportBackend.EosP2P)
            {
                ActiveBackend = TransportBackend.UdpLiteNetLib;
            }
            _transport = ActiveBackend == TransportBackend.TcpLan ? (ITransport)_tcpTransport : (ITransport)_udpTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;
            _lastWasEosLobby = false;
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

            WorldMetadata meta = PrepareHostSessionMetadata();
            string modeLabel = ActiveBackend == TransportBackend.TcpLan ? "TCP" : "UDP";
            StatusMessage = "Host " + modeLabel + " activo (" + meta.ShortWorldId + ") :" + port;
            AddSystemChat("Servidor " + modeLabel + " iniciado en puerto " + port + " [Mundo " + meta.ShortWorldId + "].");
            return true;
        }

        public bool StartServerlessP2PHost(int port)
        {
            Shutdown();
            ActiveBackend = TransportBackend.UdpLiteNetLib;
            _transport = _udpTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;
            _lastHostPort = port;

            string err;
            if (!_udpTransport.StartServerlessP2PHost(port, out err))
            {
                StatusMessage = "Error iniciando Host P2P: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            LocalPlayerId = 1;
            _handshakeDone = true;
            CurrentPingMs = 0;

            WorldMetadata meta = PrepareHostSessionMetadata();
            StatusMessage = "Analizando red P2P (" + meta.ShortWorldId + ")...";
            AddSystemChat("Analizando red (UPnP / STUN / IPv6 / VPN) para crear codigo P2P sin servidor...");
            return true;
        }

        public bool ConnectServerlessP2P(string hostCode)
        {
            Shutdown();
            ActiveBackend = TransportBackend.UdpLiteNetLib;
            _transport = _udpTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;

            string err;
            if (!_udpTransport.ConnectServerlessP2P(hostCode, out err))
            {
                StatusMessage = "Error P2P: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            _handshakeDone = false;
            StatusMessage = "Conectando P2P sin servidor...";
            return true;
        }

        public bool AddServerlessClientPunchCode(string clientCode)
        {
            if (_transport != _udpTransport || Role != NetworkRole.Host) return false;
            string msg;
            bool ok = _udpTransport.AddServerlessClientPunchCode(clientCode, out msg);
            if (!string.IsNullOrEmpty(msg)) AddSystemChat(msg);
            return ok;
        }

        public bool StartOnlineHost(string relayHost, int relayPort)
        {
            Shutdown();
            ActiveBackend = TransportBackend.UdpLiteNetLib;
            _transport = _udpTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;

            string err;
            if (!_udpTransport.StartOnlineHost(relayHost, relayPort, out err))
            {
                StatusMessage = "Error creando sala online: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            LocalPlayerId = 1;
            _handshakeDone = true;
            CurrentPingMs = 0;

            WorldMetadata meta = PrepareHostSessionMetadata();
            StatusMessage = "Host Online (" + meta.ShortWorldId + ") esperando codigo...";
            AddSystemChat("Conectando al servidor de salas (" + relayHost + ":" + relayPort + ")...");
            return true;
        }

        public bool StartEosHost()
        {
            Shutdown();
            ActiveBackend = TransportBackend.EosP2P;
            _transport = _eosTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;
            _lastWasEosLobby = false;

            string err;
            if (!_eosTransport.StartEosHost(out err))
            {
                StatusMessage = "Error creando sala online: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            LocalPlayerId = 1;
            _handshakeDone = true;
            CurrentPingMs = 0;

            WorldMetadata meta = PrepareHostSessionMetadata();
            StatusMessage = "Creando sala online (" + meta.ShortWorldId + ")...";
            AddSystemChat("Creando sala online gratuita (cross-platform, sin puertos)...");
            return true;
        }

        public bool ConnectEosRoom(string roomCode)
        {
            Shutdown();
            ActiveBackend = TransportBackend.EosP2P;
            _transport = _eosTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;
            _lastWasEosLobby = true;
            _lastEosRoomCode = (roomCode ?? "").Trim().ToUpperInvariant();

            string err;
            StatusMessage = "Uniendose a sala " + _lastEosRoomCode + "...";
            if (!_eosTransport.ConnectEosRoom(_lastEosRoomCode, out err))
            {
                StatusMessage = "No se pudo unir: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            _handshakeDone = false;
            return true;
        }

        public bool StartSteamHost(bool friendsOnly)
        {
            Shutdown();
            ActiveBackend = TransportBackend.SteamP2P;
            _transport = _steamTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;
            _lastWasEosLobby = false;

            string err;
            if (!_steamTransport.StartSteamHost(friendsOnly, 8, out err))
            {
                StatusMessage = "Error creando sala Steam: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            LocalPlayerId = 1;
            _handshakeDone = true;
            CurrentPingMs = 0;

            WorldMetadata meta = PrepareHostSessionMetadata();
            StatusMessage = "Creando sala Steam (" + meta.ShortWorldId + ")...";
            AddSystemChat("Creando sala P2P en Steam (" + (friendsOnly ? "Solo Amigos" : "Amigos + Codigo") + ")...");
            return true;
        }

        public bool ConnectSteamLobbyCode(string code)
        {
            ulong lobbyId;
            if (!SteamTransport.TryParseLobbyCode(code, out lobbyId))
            {
                StatusMessage = "Codigo de sala Steam invalido.";
                AddSystemChat(StatusMessage);
                return false;
            }
            return ConnectSteamLobby(lobbyId);
        }

        public bool ConnectSteamLobby(ulong lobbyId)
        {
            Shutdown();
            ActiveBackend = TransportBackend.SteamP2P;
            _transport = _steamTransport;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = true;
            _lastSteamLobbyId = lobbyId;

            string code = SteamTransport.EncodeLobbyCode(lobbyId);
            string err;
            StatusMessage = "Entrando a sala Steam " + code + "...";
            if (!_steamTransport.ConnectSteamLobby(lobbyId, out err))
            {
                StatusMessage = "No se pudo unir a sala Steam: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            _handshakeDone = false;
            return true;
        }

        public bool Connect(string ip, int port)
        {
            Shutdown();
            if (ActiveBackend == TransportBackend.SteamP2P || ActiveBackend == TransportBackend.EosP2P)
            {
                ActiveBackend = TransportBackend.UdpLiteNetLib;
            }
            _transport = ActiveBackend == TransportBackend.TcpLan ? (ITransport)_tcpTransport : (ITransport)_udpTransport;
            _lastHostIp = ip;
            _lastHostPort = port;
            _lastWasOnlineRoom = false;
            _lastWasSteamLobby = false;
            _lastWasEosLobby = false;

            string err;
            StatusMessage = "Conectando (" + (ActiveBackend == TransportBackend.TcpLan ? "TCP" : "UDP") + ") a " + ip + ":" + port + "...";
            if (!_transport.ConnectClient(ip, port, out err))
            {
                StatusMessage = "No se pudo conectar: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            _handshakeDone = false;
            if (ActiveBackend == TransportBackend.TcpLan)
            {
                StatusMessage = "Conectado, esperando handshake...";
            }
            return true;
        }

        public bool ConnectOnlineRoom(string relayHost, int relayPort, string roomCode)
        {
            Shutdown();
            ActiveBackend = TransportBackend.UdpLiteNetLib;
            _transport = _udpTransport;
            _lastWasOnlineRoom = true;
            _lastWasSteamLobby = false;
            _lastRelayHost = relayHost;
            _lastRelayPort = relayPort;
            _lastRoomCode = (roomCode ?? "").Trim().ToUpperInvariant();

            string err;
            StatusMessage = "Buscando sala " + _lastRoomCode + "...";
            if (!_udpTransport.ConnectOnlineRoom(relayHost, relayPort, _lastRoomCode, out err))
            {
                StatusMessage = "No se pudo unir a sala: " + err;
                AddSystemChat(StatusMessage);
                return false;
            }

            _handshakeDone = false;
            return true;
        }

        public bool Reconnect()
        {
            if (_lastWasEosLobby && !string.IsNullOrEmpty(_lastEosRoomCode))
            {
                return ConnectEosRoom(_lastEosRoomCode);
            }
            if (_lastWasSteamLobby && _lastSteamLobbyId != 0UL)
            {
                return ConnectSteamLobby(_lastSteamLobbyId);
            }
            if (_lastWasOnlineRoom && !string.IsNullOrEmpty(_lastRoomCode))
            {
                return ConnectOnlineRoom(_lastRelayHost, _lastRelayPort, _lastRoomCode);
            }
            if (string.IsNullOrEmpty(_lastHostIp) || _lastHostPort <= 0)
            {
                AddSystemChat("No hay ultima direccion para reconectar.");
                return false;
            }
            return Connect(_lastHostIp, _lastHostPort);
        }

        public void Shutdown()
        {
            _pendingTransferShutdownAt = -1f;
            _pendingPeerDisconnects.Clear();
            if (SessionAuthority.IsLocalAuthority && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.SaveHostSidecarNow();
            }
            if (_transport != null) _transport.Stop();
            ClearAllRemotePlayers();
            LocalPlayerId = 0;
            _sessionClientUuid = null;
            _handshakeDone = false;
            _awaitingHostMigration = false;
            _isHotMigrationReconnect = false;
            CurrentPingMs = 0;
            StatusMessage = "Desconectado";
            SessionAuthority.Reset();
            SceneRegistry.Invalidate();
            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.ResetSyncState();
            }
        }

        public RemotePlayerInfo FindPlayerByPeerId(int peerId)
        {
            RemotePlayerInfo info;
            return _players.TryGetValue(peerId, out info) ? info : null;
        }

        public RemotePlayerInfo FindPlayerByUuid(string playerUuid)
        {
            if (string.IsNullOrEmpty(playerUuid)) return null;
            foreach (RemotePlayerInfo rp in _players.Values)
            {
                if (rp.PlayerUuid == playerUuid) return rp;
            }
            return null;
        }

        public void SendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            text = text.Trim();
            if (text.Length == 0) return;

            string sender = Plugin.Instance != null ? Plugin.Instance.EffectivePlayerName : "Rancher";
            AddChat(sender, text, false);

            if (!IsConnectedOrHosting) return;

            using (PacketWriter pw = PacketWriter.Rent())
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
                _transport.Broadcast(type, payload, exceptPeerId, true);
            }
            else if (_transport.Role == NetworkRole.Client && _handshakeDone)
            {
                _transport.SendToServer(type, payload, true);
            }
        }

        public void SendUnreliable(PacketType type, byte[] payload, int exceptPeerId)
        {
            if (_transport.Role == NetworkRole.Host)
            {
                _transport.Broadcast(type, payload, exceptPeerId, false);
            }
            else if (_transport.Role == NetworkRole.Client && _handshakeDone)
            {
                _transport.SendToServer(type, payload, false);
            }
        }

        public void SendToPeer(int peerId, PacketType type, byte[] payload)
        {
            if (_transport.Role == NetworkRole.Host)
            {
                _transport.SendToPeer(peerId, type, payload, true);
            }
        }

        public bool RequestTransferHost()
        {
            if (!SessionAuthority.IsLocalAuthority || _players.Count == 0)
            {
                AddSystemChat("No hay otro jugador conectado para ceder el Host.");
                return false;
            }
            AuthorityMember next = SessionAuthority.GetNextAuthorityCandidate();
            if (next == null)
            {
                AddSystemChat("No hay candidato valido para migracion de Host.");
                return false;
            }

            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.SaveHostSidecarNow();
            }

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(next.PlayerUuid ?? string.Empty);
                pw.WriteString(next.Name ?? string.Empty);
                SendReliable(PacketType.HostMigrationNotice, pw.ToArray(), -1);
            }
            AddSystemChat("Cediendo autoridad de Host a " + next.Name + "...");
            // Brief flush window so reliable HostMigrationNotice actually reaches peers before closing socket
            _pendingTransferShutdownAt = Time.realtimeSinceStartup + 0.15f;
            return true;
        }

        private void Update()
        {
            _eosTransport.TickPlatform();
            _steamTransport.EnsureGlobalCallbacks();
            if (SteamTransport.IsSteamAvailable()
                && GameContext.Instance != null
                && GameContext.Instance.AutoSaveDirector != null
                && !WorldSyncController.IsLoadingWorld())
            {
                ulong pendingLobbyId;
                if (_steamTransport.TryDequeuePendingJoinLobby(out pendingLobbyId))
                {
                    AddSystemChat("Aceptando invitacion de Steam...");
                    ConnectSteamLobby(pendingLobbyId);
                }
            }

            float now = Time.realtimeSinceStartup;

            if (_pendingTransferShutdownAt > 0f && now >= _pendingTransferShutdownAt)
            {
                _pendingTransferShutdownAt = -1f;
                Shutdown();
                return;
            }

            if (_pendingPeerDisconnects.Count > 0 && _transport != null)
            {
                _pendingDisconnectScratch.Clear();
                foreach (KeyValuePair<int, float> kv in _pendingPeerDisconnects)
                {
                    if (now >= kv.Value) _pendingDisconnectScratch.Add(kv.Key);
                }
                for (int i = 0; i < _pendingDisconnectScratch.Count; i++)
                {
                    int pid = _pendingDisconnectScratch[i];
                    _pendingPeerDisconnects.Remove(pid);
                    _transport.DisconnectPeer(pid);
                }
                _pendingDisconnectScratch.Clear();
            }

            // Always drain queued transport events even if TCP LAN already transitioned Role to Offline on disconnect
            if (_transport != null)
            {
                _transport.DrainEvents(_events);
            }
            else
            {
                _events.Clear();
            }

            if (!IsConnectedOrHosting && _events.Count == 0) return;

            if (IsConnectedOrHosting && _awaitingHostMigration && now >= _migrationDeadline)
            {
                _awaitingHostMigration = false;
                _isHotMigrationReconnect = false;
                AddSystemChat("Tiempo de espera de migracion de Host agotado.");
                Shutdown();
                return;
            }

            for (int i = 0; i < _events.Count; i++)
            {
                TransportEvent ev = _events[i];
                if (!IsConnectedOrHosting && ev.Kind != TransportEvent.EventKind.ClientDisconnected && ev.Kind != TransportEvent.EventKind.Error)
                {
                    continue;
                }
                try
                {
                    ProcessEvent(ev);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError("[SRMP] Excepcion procesando evento de red (" + ev.Kind + "): " + ex);
                }
            }
            _events.Clear();

            if (!IsConnectedOrHosting) return;

            if (_transport.Role == NetworkRole.Client && _handshakeDone && now >= _nextPingTime)
            {
                _nextPingTime = Time.realtimeSinceStartup + 2.0f;
                _pingSeq++;
                _pingSentRealtime = Time.realtimeSinceStartup;
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteInt32(_pingSeq);
                    _transport.SendToServer(PacketType.Ping, pw.ToArray(), false);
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
                    if (!TryHandleHostLossMigration(ev.Message))
                    {
                        AddSystemChat(ev.Message ?? "Desconectado del servidor.");
                        Shutdown();
                    }
                    break;

                case TransportEvent.EventKind.HostMigrated:
                    if (ev.PeerId == 0)
                    {
                        if (!TryHandleHostLossMigration("El Host se desconecto."))
                        {
                            AddSystemChat("El Host se desconecto.");
                            Shutdown();
                        }
                    }
                    else
                    {
                        StatusMessage = "Reconectando al nuevo Host en sala " + (ev.Message ?? _lastRoomCode) + "...";
                        AddSystemChat("Nuevo Host listo en sala " + (ev.Message ?? _lastRoomCode) + "; reconectando en caliente...");
                    }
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
                    if (Role == NetworkRole.Host && ev.Message != null && ev.Message.StartsWith("Sala online creada"))
                    {
                        StatusMessage = "Host Online | Sala: " + ActiveRoomCode;
                        AddSystemChat(ev.Message);
                    }
                    else if (Role == NetworkRole.Host && ev.Message != null && ev.Message.StartsWith("Sala Steam creada"))
                    {
                        StatusMessage = "Host Steam | Codigo: " + ActiveRoomCode;
                        AddSystemChat(ev.Message);
                    }
                    else if (Role == NetworkRole.Host && ev.Message != null && ev.Message.StartsWith("Sala EOS creada"))
                    {
                        StatusMessage = "Host Online | Codigo: " + ActiveRoomCode;
                        AddSystemChat(ev.Message);
                    }
                    else if (Role == NetworkRole.Host && ev.Message != null && ev.Message.StartsWith("Host P2P listo"))
                    {
                        StatusMessage = "Host P2P | " + LocalP2PDiagnosis;
                        AddSystemChat(ev.Message);
                    }
                    else
                    {
                        AddSystemChat("Red: " + ev.Message);
                    }
                    Plugin.Log.LogInfo("[SRMP] " + ev.Message);
                    break;
            }
        }

        private bool TryHandleHostLossMigration(string reason)
        {
            if (!SessionAuthority.IsClientMode) return false;
            if (WorldSyncController.Instance == null || !WorldSyncController.IsInWorld() || !WorldSyncController.Instance.IsClientWorldReady)
            {
                return false;
            }

            AuthorityMember nextCandidate = SessionAuthority.GetNextAuthorityCandidate();
            if (nextCandidate == null) return false;

            string oldAuthorityUuid = SessionAuthority.AuthorityPlayerUuid;
            RemotePlayerInfo oldHost = FindPlayerByUuid(oldAuthorityUuid);
            if (oldHost != null)
            {
                RemoveRemotePlayer(oldHost.PlayerId);
            }

            if (nextCandidate.PlayerUuid == SessionIdentity.LocalPlayerUuid)
            {
                // Open Host transport FIRST before mutating local world authority so failures never leave half-mutated state
                bool promotedTransport = false;
                string err = null;
                if (_lastWasEosLobby && _transport == _eosTransport)
                {
                    promotedTransport = _eosTransport.PromoteClientToEosHost(out err);
                }
                else if (_lastWasSteamLobby && _transport == _steamTransport)
                {
                    promotedTransport = _steamTransport.PromoteClientToSteamHost(out err);
                }
                else if (_lastWasOnlineRoom && _transport == _udpTransport && !string.IsNullOrEmpty(_lastRoomCode))
                {
                    promotedTransport = _udpTransport.PromoteClientToOnlineHost(_lastRoomCode, out err);
                }
                else
                {
                    int targetPort = _lastHostPort > 0 ? _lastHostPort : 27015;
                    promotedTransport = _transport.StartHost(targetPort, out err);
                    if (!promotedTransport)
                    {
                        promotedTransport = _transport.StartHost(targetPort + 1, out err);
                    }
                }

                if (!promotedTransport)
                {
                    AddSystemChat("No se pudo abrir transporte como nuevo Host: " + (err ?? "error desconocido"));
                    return false;
                }

                // Promote this client to authoritative Host in-place without reloading the scene!
                SessionAuthority.PromoteLocalToAuthority(oldAuthorityUuid);
                WorldSyncController.Instance.PromoteClientWorldToAuthority();

                // Remove stale client entries & discard paired disconnect events from the same frame
                // (prevents ClientDisconnected + HostMigrated(0) from calling Shutdown on the newly promoted Host)
                ClearAllRemotePlayers();
                _events.Clear();

                LocalPlayerId = 1;
                _handshakeDone = true;
                _awaitingHostMigration = false;
                _isHotMigrationReconnect = false;
                CurrentPingMs = 0;

                string shortWorld = SessionIdentity.CurrentWorld != null ? SessionIdentity.CurrentWorld.ShortWorldId : "--------";
                if (_lastWasEosLobby)
                {
                    StatusMessage = "Host Online (Migrado) | Codigo: " + ActiveRoomCode;
                }
                else if (_lastWasSteamLobby)
                {
                    StatusMessage = "Host Steam (Migrado) | Codigo: " + ActiveRoomCode;
                }
                else if (_lastWasOnlineRoom)
                {
                    StatusMessage = "Host Online (Migrado) | Sala: " + _lastRoomCode;
                }
                else
                {
                    StatusMessage = "Host (Migrado " + shortWorld + ")";
                }
                AddSystemChat("Migracion de Host en caliente completada: ahora eres la Autoridad del mundo!");
                Plugin.Log.LogInfo("[SRMP] Cliente promovido a Host en caliente sin recargar escena.");

                try
                {
                    if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null)
                    {
                        GameContext.Instance.AutoSaveDirector.SaveAllNow();
                    }
                }
                catch (Exception saveEx)
                {
                    Plugin.Log.LogWarning("[SRMP] No se pudo escribir el guardado local inicial tras migracion: " + saveEx.Message);
                }
                return true;
            }

            // Another peer is the elected candidate; stay in-world and wait for EOS/Steam Lobby or Relay handover
            if (_lastWasEosLobby && _transport == _eosTransport && _eosTransport.IsRunning)
            {
                SessionAuthority.UnregisterMemberByUuid(oldAuthorityUuid);
                _eosTransport.BeginWaitingForMigratedHost();
                _awaitingHostMigration = true;
                _isHotMigrationReconnect = true;
                _handshakeDone = false;
                _migrationDeadline = Time.realtimeSinceStartup + 12.0f;
                StatusMessage = "Migrando Host Online a " + nextCandidate.Name + "...";
                AddSystemChat("Host desconectado. Esperando migracion en caliente hacia " + nextCandidate.Name + "...");
                return true;
            }
            if (_lastWasSteamLobby && _transport == _steamTransport && _steamTransport.IsRunning)
            {
                SessionAuthority.UnregisterMemberByUuid(oldAuthorityUuid);
                _steamTransport.BeginWaitingForMigratedHost();
                _awaitingHostMigration = true;
                _isHotMigrationReconnect = true;
                _handshakeDone = false;
                _migrationDeadline = Time.realtimeSinceStartup + 12.0f;
                StatusMessage = "Migrando Host Steam a " + nextCandidate.Name + "...";
                AddSystemChat("Host desconectado. Esperando migracion en caliente en Steam hacia " + nextCandidate.Name + "...");
                return true;
            }
            if (_lastWasOnlineRoom && _transport == _udpTransport && _udpTransport.IsRunning)
            {
                SessionAuthority.UnregisterMemberByUuid(oldAuthorityUuid);
                _awaitingHostMigration = true;
                _isHotMigrationReconnect = true;
                _handshakeDone = false;
                _migrationDeadline = Time.realtimeSinceStartup + 12.0f;
                StatusMessage = "Migrando Host a " + nextCandidate.Name + "...";
                AddSystemChat("Host desconectado. Esperando migracion en caliente hacia " + nextCandidate.Name + "...");
                return true;
            }

            return false;
        }

        private void SendHandshake()
        {
            StatusMessage = _isHotMigrationReconnect ? "Reconectando al nuevo Host..." : "Conectado, esperando handshake...";
            string name = Plugin.Instance != null ? Plugin.Instance.EffectivePlayerName : "Rancher";
            string uuidToSend = !string.IsNullOrEmpty(_sessionClientUuid) ? _sessionClientUuid : SessionIdentity.LocalPlayerUuid;
            string currentWorldUuid = (SessionIdentity.CurrentWorld != null) ? (SessionIdentity.CurrentWorld.WorldUUID ?? string.Empty) : string.Empty;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(NetPacket.ProtocolVersion);
                pw.WriteString(uuidToSend);
                pw.WriteString(name);
                pw.WriteBool(_isHotMigrationReconnect);
                pw.WriteString(currentWorldUuid);
                _transport.SendToServer(PacketType.Handshake, pw.ToArray(), true);
            }
        }

        private void HandlePeerDisconnected(int peerId)
        {
            RemotePlayerInfo info;
            if (_players.TryGetValue(peerId, out info))
            {
                if (WorldSyncController.Instance != null)
                {
                    WorldSyncController.Instance.ReleaseOwnershipsForPeer(peerId);
                }
                SessionAuthority.UnregisterMemberByPeerId(peerId);
                AddSystemChat(info.Name + " se desconecto.");
                RemoveRemotePlayer(peerId);

                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteInt32(peerId);
                    _transport.Broadcast(PacketType.PlayerLeft, pw.ToArray(), peerId, true);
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
                    case PacketType.HandshakeRejected:
                        HandleHandshakeRejected(pr);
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
                    case PacketType.HostMigrationNotice:
                        HandleHostMigrationNotice(pr);
                        break;
                    default:
                        if (WorldSyncController.Instance != null)
                        {
                            WorldSyncController.Instance.HandleWorldPacket(pkt.Type, pkt.SenderPeerId, pr, pkt.Payload);
                        }
                        break;
                }
            }
        }

        private void HandleHostMigrationNotice(PacketReader pr)
        {
            string targetUuid = pr.ReadString();
            string targetName = pr.ReadString();
            AddSystemChat("Aviso de migracion: el Host cede autoridad a " + (string.IsNullOrEmpty(targetName) ? targetUuid : targetName) + ".");
        }

        private void HandleHandshakeServer(int peerId, PacketReader pr)
        {
            if (_transport.Role != NetworkRole.Host) return;
            int version = pr.ReadInt32();
            string peerUuid = pr.ReadString();
            string peerName = pr.ReadString();
            bool isHotMigration = pr.HasBytes(1) && pr.ReadBool();
            string peerWorldUuid = pr.HasBytes(2) ? pr.ReadString() : string.Empty;

            if (version != NetPacket.ProtocolVersion)
            {
                string reason = string.Format("Version de protocolo incompatible (cliente v{0}, servidor v{1}).", version, NetPacket.ProtocolVersion);
                Plugin.Log.LogWarning("[SRMP] " + reason + " Peer #" + peerId);
                using (PacketWriter pwRej = PacketWriter.Rent())
                {
                    pwRej.WriteString(reason);
                    _transport.SendToPeer(peerId, PacketType.HandshakeRejected, pwRej.ToArray(), true);
                }
                _pendingPeerDisconnects[peerId] = Time.realtimeSinceStartup + 0.15f;
                return;
            }

            if (string.IsNullOrEmpty(peerUuid) || peerUuid == SessionIdentity.LocalPlayerUuid)
            {
                string oldUuid = peerUuid;
                peerUuid = Guid.NewGuid().ToString("N");
                if (!string.IsNullOrEmpty(oldUuid))
                {
                    Plugin.Log.LogInfo("[SRMP] PlayerUUID igual al Host (mismo PC); asignado UUID de sesion: " + peerUuid.Substring(0, 8));
                }
            }
            else
            {
                RemotePlayerInfo existingSameUuid = FindPlayerByUuid(peerUuid);
                if (existingSameUuid != null && existingSameUuid.PlayerId != peerId)
                {
                    int stalePeerId = existingSameUuid.PlayerId;
                    Plugin.Log.LogInfo("[SRMP] Reconexion detectada para UUID " + (peerUuid.Length >= 8 ? peerUuid.Substring(0, 8) : peerUuid)
                        + "; reemplazando peer obsoleto #" + stalePeerId + " por #" + peerId);
                    HandlePeerDisconnected(stalePeerId);
                    _transport.DisconnectPeer(stalePeerId);
                }
            }
            if (string.IsNullOrEmpty(peerName)) peerName = "Rancher " + peerId;

            int joinSeq = SessionAuthority.AllocateJoinSeq();
            Vector3 hostPos = Vector3.zero;
            if (SceneContext.Instance != null && SceneContext.Instance.Player != null)
            {
                hostPos = SceneContext.Instance.Player.transform.position;
            }
            Vector3 spawnPos = hostPos;
            if (WorldSyncController.Instance != null && WorldSyncController.IsInWorld())
            {
                spawnPos = WorldSyncController.Instance.GetInitialSpawnPositionForPeer(peerUuid);
            }

            RemotePlayerInfo newPlayer = AddOrUpdateRemotePlayer(peerId, peerUuid, joinSeq, peerName, SessionIdentity.WorldInstanceId, spawnPos);
            SessionAuthority.RegisterMember(peerId, peerUuid, newPlayer.Name, joinSeq);
            AddSystemChat(newPlayer.Name + " se unio a la partida.");

            string hostName = Plugin.Instance != null ? Plugin.Instance.EffectivePlayerName : "Host";
            double worldTime = 0.0;
            int currency = 0;
            if (SceneContext.Instance != null)
            {
                if (SceneContext.Instance.TimeDirector != null)
                    worldTime = SceneContext.Instance.TimeDirector.WorldTime();
                if (SceneContext.Instance.PlayerState != null)
                    currency = SceneContext.Instance.PlayerState.GetCurrency();
            }

            WorldMetadata meta = SessionIdentity.CurrentWorld ?? new WorldMetadata();
            bool skipSaveReload = isHotMigration && !string.IsNullOrEmpty(peerWorldUuid) && peerWorldUuid == meta.WorldUUID;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(peerId);
                pw.WriteInt32(joinSeq);
                pw.WriteString(peerUuid);
                pw.WriteString(meta.WorldUUID);
                pw.WriteInt32(meta.SaveVersion);
                pw.WriteString(SessionAuthority.AuthorityPlayerUuid);
                pw.WriteDouble(worldTime);
                pw.WriteInt32(currency);
                pw.WriteBool(skipSaveReload);
                pw.WriteString(meta.WorldToken ?? string.Empty);
                pw.WriteInt32(meta.BaseCloudVersion);
                pw.WriteBool(meta.CloudSyncEnabled);

                int otherCount = 1; // Local authority
                foreach (RemotePlayerInfo other in _players.Values)
                {
                    if (other.PlayerId != peerId) otherCount++;
                }
                pw.WriteInt32(otherCount);

                // Local authority entry
                pw.WriteInt32(LocalPlayerId);
                pw.WriteString(SessionIdentity.LocalPlayerUuid);
                pw.WriteInt32(SessionAuthority.LocalJoinSeq);
                pw.WriteString(hostName);
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteVector3(hostPos);

                foreach (RemotePlayerInfo other in _players.Values)
                {
                    if (other.PlayerId == peerId) continue;
                    pw.WriteInt32(other.PlayerId);
                    pw.WriteString(other.PlayerUuid ?? string.Empty);
                    pw.WriteInt32(other.JoinSeq);
                    pw.WriteString(other.Name);
                    pw.WriteString(SessionIdentity.NormalizeInstanceId(other.InstanceId));
                    pw.WriteVector3(other.Position);
                }

                _transport.SendToPeer(peerId, PacketType.HandshakeAck, pw.ToArray(), true);
            }

            using (PacketWriter pwJoin = PacketWriter.Rent())
            {
                pwJoin.WriteInt32(peerId);
                pwJoin.WriteString(peerUuid);
                pwJoin.WriteInt32(joinSeq);
                pwJoin.WriteString(newPlayer.Name);
                pwJoin.WriteString(newPlayer.InstanceId);
                pwJoin.WriteVector3(spawnPos);
                _transport.Broadcast(PacketType.PlayerJoined, pwJoin.ToArray(), peerId, true);
            }

            if (WorldSyncController.Instance != null)
            {
                if (WorldSyncController.IsInWorld())
                {
                    if (skipSaveReload)
                    {
                        WorldSyncController.Instance.SendWorldModelToPeer(peerId);
                        AddSystemChat(newPlayer.Name + " reconectado en caliente tras migracion.");
                    }
                    else
                    {
                        WorldSyncController.Instance.SendInitialWorldToPeer(peerId, peerUuid);
                    }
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
            int localJoinSeq = pr.ReadInt32();
            string assignedUuid = pr.ReadString();
            string worldUuid = pr.ReadString();
            int saveVersion = pr.ReadInt32();
            string authorityUuid = pr.ReadString();
            double worldTime = pr.ReadDouble();
            int currency = pr.ReadInt32();
            bool hotReconnect = pr.ReadBool();
            string worldToken = pr.ReadString();
            int baseCloudVersion = pr.ReadInt32();
            bool cloudEnabled = pr.ReadBool();
            int count = pr.ReadInt32();

            if (!string.IsNullOrEmpty(assignedUuid))
            {
                _sessionClientUuid = assignedUuid;
                if (assignedUuid != SessionIdentity.LocalPlayerUuid)
                {
                    SessionIdentity.SetSessionPlayerUuid(assignedUuid);
                }
            }

            if (hotReconnect)
            {
                ClearAllRemotePlayers();
            }

            string localName = Plugin.Instance != null ? Plugin.Instance.EffectivePlayerName : "Rancher";
            SessionAuthority.BeginAsClient(worldUuid, saveVersion, authorityUuid, localJoinSeq, localName);
            if (SessionIdentity.CurrentWorld != null)
            {
                SessionIdentity.CurrentWorld.WorldToken = worldToken ?? string.Empty;
                SessionIdentity.CurrentWorld.BaseCloudVersion = baseCloudVersion;
                SessionIdentity.CurrentWorld.CloudSyncEnabled = cloudEnabled;
                SessionIdentity.CurrentWorld.LastHostPlayerUuid = authorityUuid ?? string.Empty;
            }

            for (int i = 0; i < count; i++)
            {
                int id = pr.ReadInt32();
                string uuid = pr.ReadString();
                int joinSeq = pr.ReadInt32();
                string name = pr.ReadString();
                string instId = pr.ReadString();
                Vector3 pos = pr.ReadVector3();
                AddOrUpdateRemotePlayer(id, uuid, joinSeq, name, instId, pos);
                SessionAuthority.RegisterMember(id, uuid, name, joinSeq);
            }

            _handshakeDone = true;
            _awaitingHostMigration = false;
            _isHotMigrationReconnect = false;
            StatusMessage = "Conectado (#" + LocalPlayerId + " | Mundo " + SessionIdentity.CurrentWorld.ShortWorldId + ")";
            Plugin.Log.LogInfo("[SRMP] HandshakeAck recibido: LocalPlayerId=#" + LocalPlayerId + ", Mundo=" + SessionIdentity.CurrentWorld.ShortWorldId + ", hotReconnect=" + hotReconnect);
            AddSystemChat(hotReconnect
                ? ("Reconectado en caliente al nuevo Host como #" + LocalPlayerId + "!")
                : ("Conectado como #" + LocalPlayerId + " (Mundo " + SessionIdentity.CurrentWorld.ShortWorldId + ")."));

            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.ApplyInitialWorldState(worldTime, currency);
                if (hotReconnect)
                {
                    EnsureAllAvatars();
                }
            }
        }

        private void HandleHandshakeRejected(PacketReader pr)
        {
            string reason = pr.ReadString();
            AddSystemChat("Conexion rechazada: " + reason);
            Plugin.Log.LogWarning("[SRMP] Handshake rechazado: " + reason);
            Shutdown();
        }

        private void HandlePlayerJoined(PacketReader pr)
        {
            int id = pr.ReadInt32();
            string uuid = pr.ReadString();
            int joinSeq = pr.ReadInt32();
            string name = pr.ReadString();
            string instId = pr.ReadString();
            Vector3 pos = pr.ReadVector3();
            if (id == LocalPlayerId || uuid == SessionIdentity.LocalPlayerUuid) return;
            AddOrUpdateRemotePlayer(id, uuid, joinSeq, name, instId, pos);
            SessionAuthority.RegisterMember(id, uuid, name, joinSeq);
            AddSystemChat(name + " se unio.");
        }

        private void HandlePlayerLeft(PacketReader pr)
        {
            int id = pr.ReadInt32();
            RemotePlayerInfo info;
            if (_players.TryGetValue(id, out info))
            {
                SessionAuthority.UnregisterMemberByPeerId(id);
                AddSystemChat(info.Name + " salio.");
                RemoveRemotePlayer(id);
            }
        }

        private void HandlePlayerTransform(int senderPeerId, PacketReader pr, byte[] rawPayload)
        {
            int playerId = pr.ReadInt32();
            string instanceId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
            Vector3 pos = pr.ReadVector3();
            float yaw = pr.ReadSingle();
            float pitch = pr.ReadSingle();
            bool vacActive = pr.ReadBool();
            int regionSetId = pr.ReadInt32();
            bool hasExtendedAnim = pr.HasBytes(13);
            byte animFlags = 0;
            Vector3 syncedVel = Vector3.zero;
            if (hasExtendedAnim)
            {
                animFlags = pr.ReadByte();
                syncedVel = pr.ReadVector3();
            }

            if (_transport.Role == NetworkRole.Host)
            {
                // Authenticate sender on Host: ignore transforms before handshake or with spoofed playerId
                if (senderPeerId <= 0 || !_players.ContainsKey(senderPeerId) || playerId != senderPeerId)
                {
                    return;
                }
            }

            if (playerId == LocalPlayerId) return;

            RemotePlayerInfo info = AddOrUpdateRemotePlayer(playerId, null, 0, null, instanceId, pos);
            info.InstanceId = instanceId;
            info.Position = pos;
            info.Yaw = yaw;
            info.Pitch = pitch;
            info.VacActive = vacActive;
            info.RegionSetId = regionSetId;

            if (info.Avatar != null)
            {
                bool sameInstance = info.InstanceId == SessionIdentity.LocalInstanceId;
                if (info.Avatar.gameObject.activeSelf != sameInstance)
                {
                    info.Avatar.gameObject.SetActive(sameInstance);
                }
                if (sameInstance)
                {
                    if (hasExtendedAnim)
                    {
                        info.Avatar.ApplySnapshot(pos, yaw, pitch, animFlags, syncedVel);
                    }
                    else
                    {
                        info.Avatar.ApplySnapshot(pos, yaw, pitch, vacActive);
                    }
                }
            }

            if (_transport.Role == NetworkRole.Host)
            {
                _transport.Broadcast(PacketType.PlayerTransform, rawPayload, senderPeerId, false);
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
                _transport.Broadcast(PacketType.ChatMessage, rawPayload, senderPeerId, true);
            }
        }

        private void HandlePing(int senderPeerId, PacketReader pr)
        {
            int seq = pr.ReadInt32();
            if (_transport.Role == NetworkRole.Host)
            {
                using (PacketWriter pw = PacketWriter.Rent())
                {
                    pw.WriteInt32(seq);
                    _transport.SendToPeer(senderPeerId, PacketType.Pong, pw.ToArray(), false);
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

        private RemotePlayerInfo AddOrUpdateRemotePlayer(int playerId, string uuid, int joinSeq, string name, string instanceId, Vector3 pos)
        {
            RemotePlayerInfo info;
            if (!_players.TryGetValue(playerId, out info))
            {
                info = new RemotePlayerInfo
                {
                    PlayerId = playerId,
                    PlayerUuid = uuid ?? string.Empty,
                    JoinSeq = joinSeq,
                    Name = string.IsNullOrEmpty(name) ? ("Rancher " + playerId) : name,
                    InstanceId = SessionIdentity.NormalizeInstanceId(instanceId),
                    Position = pos
                };
                _players[playerId] = info;
            }
            else
            {
                if (!string.IsNullOrEmpty(uuid)) info.PlayerUuid = uuid;
                if (joinSeq > 0) info.JoinSeq = joinSeq;
                if (!string.IsNullOrEmpty(name)) info.Name = name;
                if (!string.IsNullOrEmpty(instanceId)) info.InstanceId = instanceId;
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

            bool sameInstance = SessionIdentity.NormalizeInstanceId(info.InstanceId) == SessionIdentity.LocalInstanceId;
            if (info.Avatar != null && info.Avatar.gameObject.activeSelf != sameInstance)
            {
                info.Avatar.gameObject.SetActive(sameInstance);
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
