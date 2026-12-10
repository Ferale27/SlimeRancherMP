using System;
using System.Collections.Generic;
using System.Text;
using Steamworks;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    /// <summary>
    /// Native Steamworks P2P + Steam Lobby implementation of ITransport using Slime Rancher's
    /// own Steam AppID (433340) and built-in Steamworks.NET / steam_api64.dll.
    /// Provides zero-port-forwarding internet play, Steam Friends invites/join, Lobby codes,
    /// large-packet chunking (up to 16 MB saves), and in-lobby hot Host migration.
    /// </summary>
    public sealed class SteamTransport : ITransport
    {
        private const int ChannelReliable = 0;
        private const int ChannelUnreliable = 1;

        private const byte FrameSingle = 1;
        private const byte FrameChunk = 2;
        private const byte FrameHello = 3;
        private const byte FrameBye = 4;

        private const int MaxUnreliableBytes = 1180;
        private const int MaxChunkBytes = 61440; // ~60 KB per chunk (well under Steam's 1 MB reliable cap)
        private const int MaxPacketBytes = 16 * 1024 * 1024;
        private const int ChunkHeaderBytes = 13; // 1 frame + 4 msgId + 4 totalLen + 2 idx + 2 count
        private const string Base36Chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

        private sealed class ChunkAssembly
        {
            public int TotalLen;
            public int TotalChunks;
            public int ReceivedChunks;
            public byte[] Buffer;
            public bool[] Seen;
            public float CreatedAt;
        }

        private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();
        private readonly Dictionary<int, CSteamID> _peerIdToSteam = new Dictionary<int, CSteamID>();
        private readonly Dictionary<ulong, int> _steamToPeerId = new Dictionary<ulong, int>();
        private readonly Dictionary<string, ChunkAssembly> _reassembly = new Dictionary<string, ChunkAssembly>();
        private readonly List<string> _staleAssemblyKeys = new List<string>(8);

        private byte[] _readBuf = new byte[MaxChunkBytes + ChunkHeaderBytes + 64];
        private int _nextPeerId = 2; // Host is always PlayerId 1
        private int _nextMsgId = 1;

        private CSteamID _currentLobbyId = CSteamID.Nil;
        private CSteamID _hostSteamId = CSteamID.Nil;
        private CSteamID _oldMigratedHostId = CSteamID.Nil;
        private bool _waitingForMigratedHost;
        private bool _isRunning;
        private bool _callbacksRegistered;
        private bool _checkedCommandLineLobby;
        private ulong _pendingJoinLobbyId;
        private float _nextMigrationPollTime;
        private float _nextReassemblyCleanupTime;

        // Keep strong references to Steamworks callbacks/callresults so GC never collects them
        private Callback<GameLobbyJoinRequested_t> _cbLobbyJoinRequested;
        private Callback<P2PSessionRequest_t> _cbP2PSessionRequest;
        private Callback<P2PSessionConnectFail_t> _cbP2PSessionConnectFail;
        private Callback<LobbyChatUpdate_t> _cbLobbyChatUpdate;
        private Callback<LobbyDataUpdate_t> _cbLobbyDataUpdate;
        private CallResult<LobbyCreated_t> _crLobbyCreated;
        private CallResult<LobbyEnter_t> _crLobbyEntered;

        public NetworkRole Role { get; private set; }
        public bool IsRunning { get { return _isRunning && Role != NetworkRole.Offline; } }
        public string LobbyCode { get; private set; }
        public ulong CurrentLobbyRawId { get { return _currentLobbyId.IsValid() ? _currentLobbyId.m_SteamID : 0UL; } }

        public string ConnectionSummary
        {
            get
            {
                if (!IsRunning) return "Steam";
                string code = string.IsNullOrEmpty(LobbyCode) ? "creando..." : LobbyCode;
                if (Role == NetworkRole.Host)
                {
                    return "Steam Host (" + code + ")";
                }
                return "Steam P2P (" + code + ")";
            }
        }

        public static bool IsSteamAvailable()
        {
            try
            {
                return SteamManager.Initialized;
            }
            catch
            {
                return false;
            }
        }

        public static string GetLocalSteamName()
        {
            try
            {
                if (!SteamManager.Initialized) return string.Empty;
                return SteamFriends.GetPersonaName() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public void EnsureGlobalCallbacks()
        {
            if (!_checkedCommandLineLobby)
            {
                _checkedCommandLineLobby = true;
                CheckCommandLineConnectLobby();
            }

            if (_callbacksRegistered || !IsSteamAvailable()) return;

            try
            {
                _cbLobbyJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
                _cbP2PSessionRequest = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
                _cbP2PSessionConnectFail = Callback<P2PSessionConnectFail_t>.Create(OnP2PSessionConnectFail);
                _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
                _cbLobbyDataUpdate = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);
                _crLobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
                _crLobbyEntered = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
                _callbacksRegistered = true;
                Plugin.Log.LogInfo("[SRMP] Steamworks P2P/Lobby callbacks registrados (AppID nativo de Slime Rancher).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] No se pudieron registrar callbacks de Steamworks: " + ex.Message);
            }
        }

        private void CheckCommandLineConnectLobby()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase))
                    {
                        ulong lobbyId;
                        if (ulong.TryParse(args[i + 1], out lobbyId) && lobbyId != 0UL)
                        {
                            _pendingJoinLobbyId = lobbyId;
                            Plugin.Log.LogInfo("[SRMP] Detectado +connect_lobby en inicio de Steam: " + lobbyId);
                        }
                        break;
                    }
                }
            }
            catch
            {
            }
        }

        public bool TryDequeuePendingJoinLobby(out ulong lobbyId)
        {
            if (_pendingJoinLobbyId != 0UL)
            {
                lobbyId = _pendingJoinLobbyId;
                _pendingJoinLobbyId = 0UL;
                return true;
            }
            lobbyId = 0UL;
            return false;
        }

        public bool StartHost(int port, out string error)
        {
            return StartSteamHost(false, 8, out error);
        }

        public bool StartSteamHost(bool friendsOnly, int maxPlayers, out string error)
        {
            error = null;
            if (!IsSteamAvailable())
            {
                error = "Steam no esta inicializado (inicia el juego desde Steam).";
                return false;
            }

            Stop();
            EnsureGlobalCallbacks();

            try
            {
                SteamNetworking.AllowP2PPacketRelay(true);
                Role = NetworkRole.Host;
                _isRunning = true;
                _nextPeerId = 2;
                LobbyCode = string.Empty;
                _waitingForMigratedHost = false;

                ELobbyType lobbyType = friendsOnly
                    ? ELobbyType.k_ELobbyTypeFriendsOnly
                    : ELobbyType.k_ELobbyTypePublic;
                int clampedMax = Mathf.Clamp(maxPlayers, 2, 16);
                SteamAPICall_t call = SteamMatchmaking.CreateLobby(lobbyType, clampedMax);
                _crLobbyCreated.Set(call);
                return true;
            }
            catch (Exception ex)
            {
                Stop();
                error = ex.Message;
                return false;
            }
        }

        public bool ConnectClient(string host, int port, out string error)
        {
            return ConnectSteamLobbyCode(host, out error);
        }

        public bool ConnectSteamLobbyCode(string code, out string error)
        {
            error = null;
            ulong lobbyId;
            if (!TryParseLobbyCode(code, out lobbyId))
            {
                error = "Codigo de sala Steam invalido.";
                return false;
            }
            return ConnectSteamLobby(lobbyId, out error);
        }

        public bool ConnectSteamLobby(ulong lobbyIdRaw, out string error)
        {
            error = null;
            if (!IsSteamAvailable())
            {
                error = "Steam no esta inicializado (inicia el juego desde Steam).";
                return false;
            }
            if (lobbyIdRaw == 0UL)
            {
                error = "ID de lobby Steam invalido.";
                return false;
            }

            Stop();
            EnsureGlobalCallbacks();

            try
            {
                SteamNetworking.AllowP2PPacketRelay(true);
                Role = NetworkRole.Client;
                _isRunning = true;
                LobbyCode = EncodeLobbyCode(lobbyIdRaw);
                _waitingForMigratedHost = false;

                SteamAPICall_t call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyIdRaw));
                _crLobbyEntered.Set(call);
                return true;
            }
            catch (Exception ex)
            {
                Stop();
                error = ex.Message;
                return false;
            }
        }

        public bool OpenInviteOverlay()
        {
            if (!IsSteamAvailable() || !_currentLobbyId.IsValid()) return false;
            try
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_currentLobbyId);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error abriendo overlay de invitacion de Steam: " + ex.Message);
                return false;
            }
        }

        public bool PromoteClientToSteamHost(out string error)
        {
            error = null;
            if (!IsSteamAvailable() || !_currentLobbyId.IsValid())
            {
                error = "No hay una sala Steam activa para migrar.";
                return false;
            }

            try
            {
                if (_hostSteamId.IsValid())
                {
                    SteamNetworking.CloseP2PSessionWithUser(_hostSteamId);
                }
                _hostSteamId = CSteamID.Nil;
                _oldMigratedHostId = CSteamID.Nil;
                _waitingForMigratedHost = false;
                _peerIdToSteam.Clear();
                _steamToPeerId.Clear();
                _reassembly.Clear();
                _nextPeerId = 2;

                Role = NetworkRole.Host;
                _isRunning = true;
                LobbyCode = EncodeLobbyCode(_currentLobbyId.m_SteamID);

                CSteamID self = SteamUser.GetSteamID();
                SteamMatchmaking.SetLobbyData(_currentLobbyId, "srmp_ver", NetPacket.ProtocolVersion.ToString());
                SteamMatchmaking.SetLobbyData(_currentLobbyId, "srmp_host", GetLocalSteamName());
                SteamMatchmaking.SetLobbyData(_currentLobbyId, "srmp_host_id", self.m_SteamID.ToString());
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public void BeginWaitingForMigratedHost()
        {
            if (Role != NetworkRole.Client || !_currentLobbyId.IsValid()) return;
            _oldMigratedHostId = _hostSteamId;
            if (_hostSteamId.IsValid())
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_hostSteamId); } catch { }
            }
            _hostSteamId = CSteamID.Nil;
            _reassembly.Clear();
            _waitingForMigratedHost = true;
            _nextMigrationPollTime = Time.realtimeSinceStartup + 0.35f;
        }

        public void Stop()
        {
            if (IsSteamAvailable())
            {
                try
                {
                    if (Role == NetworkRole.Host)
                    {
                        foreach (CSteamID remote in _peerIdToSteam.Values)
                        {
                            SendControlByte(remote, FrameBye);
                            SteamNetworking.CloseP2PSessionWithUser(remote);
                        }
                    }
                    else if (Role == NetworkRole.Client && _hostSteamId.IsValid())
                    {
                        SendControlByte(_hostSteamId, FrameBye);
                        SteamNetworking.CloseP2PSessionWithUser(_hostSteamId);
                    }

                    if (_currentLobbyId.IsValid())
                    {
                        SteamMatchmaking.LeaveLobby(_currentLobbyId);
                    }
                    SteamFriends.ClearRichPresence();
                }
                catch
                {
                }
            }

            _peerIdToSteam.Clear();
            _steamToPeerId.Clear();
            _reassembly.Clear();
            _events.Clear();
            _currentLobbyId = CSteamID.Nil;
            _hostSteamId = CSteamID.Nil;
            _oldMigratedHostId = CSteamID.Nil;
            _waitingForMigratedHost = false;
            LobbyCode = string.Empty;
            Role = NetworkRole.Offline;
            _isRunning = false;
        }

        public void SendToServer(PacketType type, byte[] payload, bool reliable)
        {
            if (Role != NetworkRole.Client || !_isRunning || !_hostSteamId.IsValid() || _waitingForMigratedHost) return;
            SendPacketToSteamId(_hostSteamId, type, payload, reliable);
        }

        public void SendToPeer(int peerId, PacketType type, byte[] payload, bool reliable)
        {
            if (Role != NetworkRole.Host || !_isRunning) return;
            CSteamID target;
            if (_peerIdToSteam.TryGetValue(peerId, out target) && target.IsValid())
            {
                SendPacketToSteamId(target, type, payload, reliable);
            }
        }

        public void Broadcast(PacketType type, byte[] payload, int exceptPeerId, bool reliable)
        {
            if (Role != NetworkRole.Host || !_isRunning || _peerIdToSteam.Count == 0) return;
            foreach (KeyValuePair<int, CSteamID> kv in _peerIdToSteam)
            {
                if (kv.Key == exceptPeerId) continue;
                if (kv.Value.IsValid())
                {
                    SendPacketToSteamId(kv.Value, type, payload, reliable);
                }
            }
        }

        public void DisconnectPeer(int peerId)
        {
            if (Role != NetworkRole.Host) return;
            CSteamID target;
            if (_peerIdToSteam.TryGetValue(peerId, out target))
            {
                _peerIdToSteam.Remove(peerId);
                _steamToPeerId.Remove(target.m_SteamID);
                if (IsSteamAvailable() && target.IsValid())
                {
                    try
                    {
                        SendControlByte(target, FrameBye);
                        SteamNetworking.CloseP2PSessionWithUser(target);
                    }
                    catch { }
                }
            }
        }

        public void DrainEvents(List<TransportEvent> output)
        {
            output.Clear();
            if (!_isRunning || !IsSteamAvailable()) return;

            PollIncomingChannel(ChannelReliable);
            PollIncomingChannel(ChannelUnreliable);

            float now = Time.realtimeSinceStartup;
            if (_waitingForMigratedHost && now >= _nextMigrationPollTime)
            {
                _nextMigrationPollTime = now + 0.35f;
                TryConnectToNewLobbyHost();
            }

            if (now >= _nextReassemblyCleanupTime && _reassembly.Count > 0)
            {
                _nextReassemblyCleanupTime = now + 10.0f;
                _staleAssemblyKeys.Clear();
                foreach (KeyValuePair<string, ChunkAssembly> kv in _reassembly)
                {
                    if ((now - kv.Value.CreatedAt) > 30.0f)
                    {
                        _staleAssemblyKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _staleAssemblyKeys.Count; i++)
                {
                    _reassembly.Remove(_staleAssemblyKeys[i]);
                }
            }

            while (_events.Count > 0)
            {
                output.Add(_events.Dequeue());
            }
        }

        // --- Steamworks Callbacks ---

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t cb)
        {
            if (cb.m_steamIDLobby.IsValid())
            {
                _pendingJoinLobbyId = cb.m_steamIDLobby.m_SteamID;
                Plugin.Log.LogInfo("[SRMP] Invitacion/Union de Steam recibida para lobby " + _pendingJoinLobbyId);
            }
        }

        private void OnLobbyCreated(LobbyCreated_t cb, bool ioFailure)
        {
            if (Role != NetworkRole.Host || !_isRunning) return;

            if (ioFailure || cb.m_eResult != EResult.k_EResultOK)
            {
                string msg = "No se pudo crear sala Steam (" + (ioFailure ? "IOFailure" : cb.m_eResult.ToString()) + ").";
                Stop();
                EnqueueEvent(new TransportEvent { Kind = TransportEvent.EventKind.Error, Message = msg });
                return;
            }

            _currentLobbyId = new CSteamID(cb.m_ulSteamIDLobby);
            LobbyCode = EncodeLobbyCode(_currentLobbyId.m_SteamID);

            CSteamID self = SteamUser.GetSteamID();
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "srmp_ver", NetPacket.ProtocolVersion.ToString());
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "srmp_host", GetLocalSteamName());
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "srmp_host_id", self.m_SteamID.ToString());

            EnqueueEvent(new TransportEvent
            {
                Kind = TransportEvent.EventKind.Error,
                Message = "Sala Steam creada! Codigo: " + LobbyCode + " (o usa Invitar Amigos de Steam)"
            });
        }

        private void OnLobbyEntered(LobbyEnter_t cb, bool ioFailure)
        {
            if (Role != NetworkRole.Client || !_isRunning)
            {
                if (!ioFailure && cb.m_ulSteamIDLobby != 0UL)
                {
                    try { SteamMatchmaking.LeaveLobby(new CSteamID(cb.m_ulSteamIDLobby)); } catch { }
                }
                return;
            }

            if (ioFailure || cb.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                EChatRoomEnterResponse resp = (EChatRoomEnterResponse)cb.m_EChatRoomEnterResponse;
                string reason = ioFailure ? "Error de red con Steam." : ("No se pudo entrar a la sala Steam: " + resp);
                EnqueueEvent(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientDisconnected,
                    Message = reason
                });
                return;
            }

            _currentLobbyId = new CSteamID(cb.m_ulSteamIDLobby);
            LobbyCode = EncodeLobbyCode(_currentLobbyId.m_SteamID);

            CSteamID owner = ResolveLobbyHostSteamId();
            CSteamID self = SteamUser.GetSteamID();
            if (!owner.IsValid() || owner == self)
            {
                EnqueueEvent(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientDisconnected,
                    Message = owner == self
                        ? "No puedes unirte a tu propia sala Steam desde la misma cuenta."
                        : "La sala Steam ya no tiene Host activo."
                });
                return;
            }

            _hostSteamId = owner;
            SendControlByte(_hostSteamId, FrameHello);
            EnqueueEvent(new TransportEvent { Kind = TransportEvent.EventKind.ClientConnected });
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t cb)
        {
            if (!_isRunning || !_currentLobbyId.IsValid()) return;
            if (!IsMemberOfCurrentLobby(cb.m_steamIDRemote)) return;

            SteamNetworking.AcceptP2PSessionWithUser(cb.m_steamIDRemote);
            if (Role == NetworkRole.Host)
            {
                EnsureHostPeerRegistered(cb.m_steamIDRemote);
            }
        }

        private void OnP2PSessionConnectFail(P2PSessionConnectFail_t cb)
        {
            if (!_isRunning) return;

            if (Role == NetworkRole.Host)
            {
                int peerId;
                if (_steamToPeerId.TryGetValue(cb.m_steamIDRemote.m_SteamID, out peerId))
                {
                    RemoveHostPeer(cb.m_steamIDRemote.m_SteamID, peerId);
                }
            }
            else if (Role == NetworkRole.Client && !_waitingForMigratedHost && cb.m_steamIDRemote == _hostSteamId)
            {
                EnqueueEvent(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.HostMigrated,
                    PeerId = 0,
                    Message = "Conexion P2P de Steam perdida con el Host (err " + cb.m_eP2PSessionError + ")."
                });
            }
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t cb)
        {
            if (!_isRunning || !_currentLobbyId.IsValid() || cb.m_ulSteamIDLobby != _currentLobbyId.m_SteamID) return;

            uint flags = cb.m_rgfChatMemberStateChange;
            bool left = (flags & ((uint)EChatMemberStateChange.k_EChatMemberStateChangeLeft
                | (uint)EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                | (uint)EChatMemberStateChange.k_EChatMemberStateChangeKicked
                | (uint)EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0;
            if (!left) return;

            ulong changedUser = cb.m_ulSteamIDUserChanged;
            if (Role == NetworkRole.Host)
            {
                int peerId;
                if (_steamToPeerId.TryGetValue(changedUser, out peerId))
                {
                    RemoveHostPeer(changedUser, peerId);
                }
            }
            else if (Role == NetworkRole.Client && !_waitingForMigratedHost && _hostSteamId.IsValid() && changedUser == _hostSteamId.m_SteamID)
            {
                EnqueueEvent(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.HostMigrated,
                    PeerId = 0,
                    Message = "El Host salio de la sala Steam."
                });
            }
        }

        private void OnLobbyDataUpdate(LobbyDataUpdate_t cb)
        {
            if (!_isRunning || !_currentLobbyId.IsValid() || cb.m_ulSteamIDLobby != _currentLobbyId.m_SteamID) return;
            if (_waitingForMigratedHost)
            {
                TryConnectToNewLobbyHost();
            }
        }

        private void TryConnectToNewLobbyHost()
        {
            if (!_waitingForMigratedHost || !_currentLobbyId.IsValid()) return;
            CSteamID candidate = ResolveLobbyHostSteamId();
            CSteamID self = SteamUser.GetSteamID();
            if (!candidate.IsValid() || candidate == self || candidate == _oldMigratedHostId) return;

            _hostSteamId = candidate;
            _waitingForMigratedHost = false;
            SendControlByte(_hostSteamId, FrameHello);
            EnqueueEvent(new TransportEvent
            {
                Kind = TransportEvent.EventKind.HostMigrated,
                PeerId = 1,
                Message = LobbyCode
            });
            EnqueueEvent(new TransportEvent { Kind = TransportEvent.EventKind.ClientConnected });
        }

        private CSteamID ResolveLobbyHostSteamId()
        {
            if (!_currentLobbyId.IsValid()) return CSteamID.Nil;
            string explicitHostStr = SteamMatchmaking.GetLobbyData(_currentLobbyId, "srmp_host_id");
            ulong explicitHostRaw;
            if (!string.IsNullOrEmpty(explicitHostStr) && ulong.TryParse(explicitHostStr, out explicitHostRaw) && explicitHostRaw != 0UL)
            {
                CSteamID explicitId = new CSteamID(explicitHostRaw);
                if (IsMemberOfCurrentLobby(explicitId))
                {
                    return explicitId;
                }
            }
            return SteamMatchmaking.GetLobbyOwner(_currentLobbyId);
        }

        private bool IsMemberOfCurrentLobby(CSteamID userId)
        {
            if (!_currentLobbyId.IsValid() || !userId.IsValid()) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(_currentLobbyId);
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(_currentLobbyId, i) == userId)
                {
                    return true;
                }
            }
            return false;
        }

        // --- P2P Framing & Chunking ---

        private void SendControlByte(CSteamID target, byte frameType)
        {
            if (!target.IsValid()) return;
            byte[] buf = new byte[] { frameType };
            SteamNetworking.SendP2PPacket(target, buf, 1u, EP2PSend.k_EP2PSendReliable, ChannelReliable);
        }

        private void SendPacketToSteamId(CSteamID target, PacketType type, byte[] payload, bool reliable)
        {
            int payloadLen = payload != null ? payload.Length : 0;
            int wireLen = 1 + payloadLen;
            if (wireLen > MaxPacketBytes)
            {
                Plugin.Log.LogWarning("[SRMP] Steam P2P descarto paquete demasiado grande: " + wireLen + " B");
                return;
            }

            if (!reliable && (wireLen + 1) <= MaxUnreliableBytes)
            {
                byte[] pkt = new byte[1 + wireLen];
                pkt[0] = FrameSingle;
                pkt[1] = (byte)type;
                if (payloadLen > 0) Buffer.BlockCopy(payload, 0, pkt, 2, payloadLen);
                SteamNetworking.SendP2PPacket(target, pkt, (uint)pkt.Length, EP2PSend.k_EP2PSendUnreliableNoDelay, ChannelUnreliable);
                return;
            }

            if (wireLen <= MaxChunkBytes)
            {
                byte[] pkt = new byte[1 + wireLen];
                pkt[0] = FrameSingle;
                pkt[1] = (byte)type;
                if (payloadLen > 0) Buffer.BlockCopy(payload, 0, pkt, 2, payloadLen);
                SteamNetworking.SendP2PPacket(target, pkt, (uint)pkt.Length, EP2PSend.k_EP2PSendReliable, ChannelReliable);
                return;
            }

            // Large packet (e.g. WorldSaveData / WorldReplicaSync): split into ~60 KB chunks on reliable channel
            byte[] fullWire = new byte[wireLen];
            fullWire[0] = (byte)type;
            if (payloadLen > 0) Buffer.BlockCopy(payload, 0, fullWire, 1, payloadLen);

            int msgId = _nextMsgId++;
            int totalChunks = (wireLen + MaxChunkBytes - 1) / MaxChunkBytes;
            for (int c = 0; c < totalChunks; c++)
            {
                int offset = c * MaxChunkBytes;
                int len = Math.Min(MaxChunkBytes, wireLen - offset);
                byte[] chunk = new byte[ChunkHeaderBytes + len];
                chunk[0] = FrameChunk;
                WriteInt32LE(chunk, 1, msgId);
                WriteInt32LE(chunk, 5, wireLen);
                WriteUInt16LE(chunk, 9, (ushort)c);
                WriteUInt16LE(chunk, 11, (ushort)totalChunks);
                Buffer.BlockCopy(fullWire, offset, chunk, ChunkHeaderBytes, len);
                SteamNetworking.SendP2PPacket(target, chunk, (uint)chunk.Length, EP2PSend.k_EP2PSendReliable, ChannelReliable);
            }
        }

        private void PollIncomingChannel(int channel)
        {
            uint msgSize;
            int guard = 0;
            while (guard++ < 512 && SteamNetworking.IsP2PPacketAvailable(out msgSize, channel))
            {
                if (msgSize == 0) break;
                if (msgSize > (uint)_readBuf.Length)
                {
                    if (msgSize > (uint)(MaxPacketBytes + 1024))
                    {
                        // Drain oversized unexpected packet safely
                        byte[] discard = new byte[msgSize];
                        uint dRead;
                        CSteamID dSender;
                        SteamNetworking.ReadP2PPacket(discard, msgSize, out dRead, out dSender, channel);
                        continue;
                    }
                    _readBuf = new byte[msgSize + 64];
                }

                uint bytesRead;
                CSteamID sender;
                if (!SteamNetworking.ReadP2PPacket(_readBuf, (uint)_readBuf.Length, out bytesRead, out sender, channel) || bytesRead == 0)
                {
                    break;
                }

                HandleRawSteamFrame(sender, _readBuf, (int)bytesRead);
            }
        }

        private void HandleRawSteamFrame(CSteamID sender, byte[] data, int length)
        {
            byte frameType = data[0];

            if (Role == NetworkRole.Host)
            {
                if (!IsMemberOfCurrentLobby(sender)) return;

                if (frameType == FrameHello)
                {
                    EnsureHostPeerRegistered(sender);
                    return;
                }

                int peerId;
                if (!_steamToPeerId.TryGetValue(sender.m_SteamID, out peerId))
                {
                    if (frameType == FrameBye) return;
                    peerId = EnsureHostPeerRegistered(sender);
                }

                if (frameType == FrameBye)
                {
                    RemoveHostPeer(sender.m_SteamID, peerId);
                    return;
                }

                ProcessDataFrame(sender.m_SteamID, peerId, frameType, data, length);
            }
            else if (Role == NetworkRole.Client)
            {
                if (_waitingForMigratedHost || sender != _hostSteamId) return;

                if (frameType == FrameBye)
                {
                    EnqueueEvent(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.HostMigrated,
                        PeerId = 0,
                        Message = "El Host cerro la sesion Steam."
                    });
                    return;
                }

                ProcessDataFrame(sender.m_SteamID, 0, frameType, data, length);
            }
        }

        private void ProcessDataFrame(ulong senderSteamId, int peerId, byte frameType, byte[] data, int length)
        {
            if (frameType == FrameSingle)
            {
                if (length < 2) return;
                PacketType pType = (PacketType)data[1];
                int payloadLen = length - 2;
                byte[] payload = new byte[payloadLen];
                if (payloadLen > 0) Buffer.BlockCopy(data, 2, payload, 0, payloadLen);
                EmitDecodedPacket(peerId, pType, payload);
            }
            else if (frameType == FrameChunk)
            {
                if (length < ChunkHeaderBytes) return;
                int msgId = ReadInt32LE(data, 1);
                int totalLen = ReadInt32LE(data, 5);
                int chunkIdx = ReadUInt16LE(data, 9);
                int totalChunks = ReadUInt16LE(data, 11);

                if (totalLen <= 0 || totalLen > MaxPacketBytes || totalChunks <= 0 || chunkIdx >= totalChunks) return;

                string key = senderSteamId.ToString() + ":" + msgId;
                ChunkAssembly asm;
                if (!_reassembly.TryGetValue(key, out asm))
                {
                    asm = new ChunkAssembly
                    {
                        TotalLen = totalLen,
                        TotalChunks = totalChunks,
                        ReceivedChunks = 0,
                        Buffer = new byte[totalLen],
                        Seen = new bool[totalChunks],
                        CreatedAt = Time.realtimeSinceStartup
                    };
                    _reassembly[key] = asm;
                }

                if (chunkIdx < asm.Seen.Length && !asm.Seen[chunkIdx])
                {
                    int destOffset = chunkIdx * MaxChunkBytes;
                    int sliceLen = length - ChunkHeaderBytes;
                    if (destOffset + sliceLen > asm.TotalLen)
                    {
                        _reassembly.Remove(key);
                        return;
                    }
                    Buffer.BlockCopy(data, ChunkHeaderBytes, asm.Buffer, destOffset, sliceLen);
                    asm.Seen[chunkIdx] = true;
                    asm.ReceivedChunks++;

                    if (asm.ReceivedChunks == asm.TotalChunks)
                    {
                        _reassembly.Remove(key);
                        if (asm.Buffer.Length >= 1)
                        {
                            PacketType pType = (PacketType)asm.Buffer[0];
                            int payloadLen = asm.Buffer.Length - 1;
                            byte[] payload = new byte[payloadLen];
                            if (payloadLen > 0) Buffer.BlockCopy(asm.Buffer, 1, payload, 0, payloadLen);
                            EmitDecodedPacket(peerId, pType, payload);
                        }
                    }
                }
            }
        }

        private void EmitDecodedPacket(int peerId, PacketType type, byte[] payload)
        {
            EnqueueEvent(new TransportEvent
            {
                Kind = TransportEvent.EventKind.PacketReceived,
                PeerId = peerId,
                Packet = new NetPacket(type, peerId, payload)
            });
        }

        private int EnsureHostPeerRegistered(CSteamID remote)
        {
            int existing;
            if (_steamToPeerId.TryGetValue(remote.m_SteamID, out existing))
            {
                return existing;
            }
            int peerId = _nextPeerId++;
            _steamToPeerId[remote.m_SteamID] = peerId;
            _peerIdToSteam[peerId] = remote;
            EnqueueEvent(new TransportEvent
            {
                Kind = TransportEvent.EventKind.PeerConnected,
                PeerId = peerId
            });
            return peerId;
        }

        private void RemoveHostPeer(ulong steamRaw, int peerId)
        {
            _steamToPeerId.Remove(steamRaw);
            _peerIdToSteam.Remove(peerId);
            try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(steamRaw)); } catch { }
            EnqueueEvent(new TransportEvent
            {
                Kind = TransportEvent.EventKind.PeerDisconnected,
                PeerId = peerId
            });
        }

        private void EnqueueEvent(TransportEvent ev)
        {
            _events.Enqueue(ev);
        }

        // --- Lobby Code Base36 Helpers ---

        public static string EncodeLobbyCode(ulong lobbyId)
        {
            if (lobbyId == 0UL) return string.Empty;
            StringBuilder sb = new StringBuilder(16);
            ulong v = lobbyId;
            while (v > 0UL)
            {
                sb.Insert(0, Base36Chars[(int)(v % 36UL)]);
                v /= 36UL;
            }
            return sb.ToString();
        }

        public static bool TryParseLobbyCode(string input, out ulong lobbyId)
        {
            lobbyId = 0UL;
            if (string.IsNullOrEmpty(input)) return false;
            string cleaned = input.Trim().Replace("-", "").Replace(" ", "").ToUpperInvariant();
            if (cleaned.Length == 0) return false;

            // Accept raw 64-bit decimal Steam lobby IDs (>= 15 digits)
            if (cleaned.Length >= 15)
            {
                bool allDigits = true;
                for (int i = 0; i < cleaned.Length; i++)
                {
                    if (cleaned[i] < '0' || cleaned[i] > '9') { allDigits = false; break; }
                }
                if (allDigits && ulong.TryParse(cleaned, out lobbyId) && lobbyId != 0UL)
                {
                    return true;
                }
            }

            // Decode Base36 lobby code
            ulong acc = 0UL;
            for (int i = 0; i < cleaned.Length; i++)
            {
                int digit = Base36Chars.IndexOf(cleaned[i]);
                if (digit < 0) return false;
                if (acc > (ulong.MaxValue - (ulong)digit) / 36UL) return false;
                acc = acc * 36UL + (ulong)digit;
            }
            if (acc == 0UL) return false;
            lobbyId = acc;
            return true;
        }

        private static void WriteInt32LE(byte[] buf, int offset, int val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 16) & 0xFF);
            buf[offset + 3] = (byte)((val >> 24) & 0xFF);
        }

        private static int ReadInt32LE(byte[] buf, int offset)
        {
            return buf[offset]
                | (buf[offset + 1] << 8)
                | (buf[offset + 2] << 16)
                | (buf[offset + 3] << 24);
        }

        private static void WriteUInt16LE(byte[] buf, int offset, ushort val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
        }

        private static int ReadUInt16LE(byte[] buf, int offset)
        {
            return buf[offset] | (buf[offset + 1] << 8);
        }
    }
}
