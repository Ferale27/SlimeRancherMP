using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SlimeRancherMP.Net
{
    internal static class RelayProtocol
    {
        public const string GameConnectionKey = "SRMP_GAME_V1";
        public const string RelayConnectionKey = "SRMP_RELAY_V1";

        public const byte MsgCreateRoom = 1;
        public const byte MsgRoomCreated = 2;
        public const byte MsgJoinRoom = 3;
        public const byte MsgRoomFound = 4;
        public const byte MsgJoinError = 5;
        public const byte MsgActivateRelay = 6;
        public const byte MsgRelayPeerConnected = 7;
        public const byte MsgRelayPeerDisconnected = 8;
        public const byte MsgRelayDataToHost = 9;
        public const byte MsgRelayDataToClient = 10;
        public const byte MsgRelayBroadcastToClients = 11;
        public const byte MsgDisconnectRelayPeer = 12;
        public const byte MsgRoomClosed = 13;
        public const byte MsgHeartbeat = 14;
        public const byte MsgClaimRoomHost = 15;
        public const byte MsgHostMigrated = 16;
    }

    /// <summary>
    /// LiteNetLib UDP implementation of ITransport.
    /// Supports direct UDP connections (LAN/IP), automatic large-packet chunking
    /// for WorldSaveData, NAT punchthrough via room code, and transparent relay fallback.
    /// </summary>
    public sealed class LiteNetLibTransport : ITransport
    {
        private const int MaxChunkPayload = 8192;
        private const int RelayPeerIdOffset = 100000;
        private const float PunchTimeoutSeconds = 3.2f;
        private const float RelayHeartbeatSeconds = 3.0f;

        private sealed class ChunkAssembly
        {
            public PacketType Type;
            public int TotalChunks;
            public int ReceivedChunks;
            public byte[] Buffer;
            public bool[] Seen;
        }

        private readonly EventBasedNetListener _listener = new EventBasedNetListener();
        private readonly EventBasedNatPunchListener _natListener = new EventBasedNatPunchListener();
        private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();

        private readonly Dictionary<int, NetPeer> _peersById = new Dictionary<int, NetPeer>();
        private readonly Dictionary<int, int> _netPeerIdToSrmpId = new Dictionary<int, int>();
        private readonly HashSet<int> _relayedPeerIds = new HashSet<int>();
        private readonly Dictionary<long, ChunkAssembly> _chunkAssemblies = new Dictionary<long, ChunkAssembly>();
        private readonly List<long> _cleanupChunkKeys = new List<long>(16);

        private NetManager _net;
        private NetPeer _directServerPeer;
        private NetPeer _relayPeer;
        private int _nextPeerId = 2; // Host is always PlayerId 1; clients start at 2
        private int _nextMsgId = 1;

        private bool _onlineMode;
        private bool _usingRelayFallback;
        private bool _clientAwaitingPunch;
        private bool _clientPunchSent;
        private string _roomCode = "";
        private string _relayHost = "";
        private int _relayPort;
        private IPEndPoint _relayEndPoint;
        private int _myRelayClientId;
        private float _punchStartTime;
        private float _nextHeartbeatTime;

        public NetworkRole Role { get; private set; }
        public bool IsRunning { get { return _net != null && _net.IsRunning && Role != NetworkRole.Offline; } }
        public bool IsOnlineRoomMode { get { return _onlineMode; } }
        public string RoomCode { get { return _roomCode; } }
        public bool IsUsingRelayFallback { get { return _usingRelayFallback; } }

        public string ConnectionSummary
        {
            get
            {
                if (!_onlineMode)
                {
                    return _net != null ? ("UDP :" + _net.LocalPort) : "UDP";
                }
                string codeText = string.IsNullOrEmpty(_roomCode) ? "creando..." : _roomCode;
                if (Role == NetworkRole.Host)
                {
                    return "Sala " + codeText + (_relayedPeerIds.Count > 0 ? " (P2P+Relay)" : " (Online)");
                }
                return "Sala " + codeText + (_usingRelayFallback ? " (Relay)" : " (P2P)");
            }
        }

        public LiteNetLibTransport()
        {
            HookEvents();
        }

        private void HookEvents()
        {
            _listener.ConnectionRequestEvent += OnConnectionRequest;
            _listener.PeerConnectedEvent += OnPeerConnected;
            _listener.PeerDisconnectedEvent += OnPeerDisconnected;
            _listener.NetworkReceiveEvent += OnNetworkReceive;
            _listener.NetworkErrorEvent += OnNetworkError;

            _natListener.NatIntroductionSuccess += OnNatIntroductionSuccess;
        }

        private void ConfigureNetManager()
        {
            _net = new NetManager(_listener);
            _net.NatPunchEnabled = true;
            _net.UnconnectedMessagesEnabled = true;
            _net.AutoRecycle = true;
            _net.UnsyncedEvents = false;
            _net.IPv6Enabled = false;
            _net.DisconnectTimeout = 15000;
            _net.PingInterval = 1500;
            _net.UpdateTime = 15;
            _net.ChannelsCount = 2;
            _net.NatPunchModule.Init(_natListener);
        }

        public bool StartHost(int port, out string error)
        {
            Stop();
            error = null;
            _onlineMode = false;
            _roomCode = "";

            try
            {
                ConfigureNetManager();
                if (!_net.Start(port))
                {
                    error = "No se pudo abrir el puerto UDP " + port + ".";
                    Stop();
                    return false;
                }
                Role = NetworkRole.Host;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Stop();
                return false;
            }
        }

        public bool StartOnlineHost(string relayHost, int relayPort, out string error)
        {
            Stop();
            error = null;
            _onlineMode = true;
            _roomCode = "";
            _relayHost = string.IsNullOrEmpty(relayHost) ? "127.0.0.1" : relayHost.Trim();
            _relayPort = relayPort > 0 && relayPort <= 65535 ? relayPort : 27016;

            try
            {
                _relayEndPoint = ResolveEndPoint(_relayHost, _relayPort);
                ConfigureNetManager();
                if (!_net.Start(0))
                {
                    error = "No se pudo iniciar socket UDP local.";
                    Stop();
                    return false;
                }

                Role = NetworkRole.Host;
                _relayPeer = _net.Connect(_relayEndPoint, RelayProtocol.RelayConnectionKey);
                if (_relayPeer == null)
                {
                    error = "No se pudo conectar al servidor de salas.";
                    Stop();
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Servidor de salas invalido (" + ex.Message + ").";
                Stop();
                return false;
            }
        }

        public bool ConnectClient(string host, int port, out string error)
        {
            Stop();
            error = null;
            _onlineMode = false;
            _roomCode = "";

            try
            {
                ConfigureNetManager();
                if (!_net.Start(0))
                {
                    error = "No se pudo iniciar socket UDP cliente.";
                    Stop();
                    return false;
                }

                Role = NetworkRole.Client;
                _directServerPeer = _net.Connect(host, port, RelayProtocol.GameConnectionKey);
                if (_directServerPeer == null)
                {
                    error = "No se pudo iniciar conexion UDP.";
                    Stop();
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Stop();
                return false;
            }
        }

        public bool ConnectOnlineRoom(string relayHost, int relayPort, string roomCode, out string error)
        {
            Stop();
            error = null;
            _onlineMode = true;
            _roomCode = (roomCode ?? "").Trim().ToUpperInvariant();
            _relayHost = string.IsNullOrEmpty(relayHost) ? "127.0.0.1" : relayHost.Trim();
            _relayPort = relayPort > 0 && relayPort <= 65535 ? relayPort : 27016;

            if (string.IsNullOrEmpty(_roomCode))
            {
                error = "Introduce un codigo de sala valido.";
                return false;
            }

            try
            {
                _relayEndPoint = ResolveEndPoint(_relayHost, _relayPort);
                ConfigureNetManager();
                if (!_net.Start(0))
                {
                    error = "No se pudo iniciar socket UDP cliente.";
                    Stop();
                    return false;
                }

                Role = NetworkRole.Client;
                _relayPeer = _net.Connect(_relayEndPoint, RelayProtocol.RelayConnectionKey);
                if (_relayPeer == null)
                {
                    error = "No se pudo conectar al servidor de salas.";
                    Stop();
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Servidor de salas invalido (" + ex.Message + ").";
                Stop();
                return false;
            }
        }

        public bool PromoteClientToOnlineHost(string roomCode, out string error)
        {
            error = null;
            string code = (roomCode ?? _roomCode ?? "").Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(code))
            {
                error = "Codigo de sala vacio para migracion.";
                return false;
            }

            if (_directServerPeer != null && _net != null)
            {
                try { _net.DisconnectPeer(_directServerPeer); }
                catch { }
                _directServerPeer = null;
            }

            _peersById.Clear();
            _netPeerIdToSrmpId.Clear();
            _relayedPeerIds.Clear();
            _chunkAssemblies.Clear();
            _nextPeerId = 2;
            _onlineMode = true;
            _roomCode = code;
            _usingRelayFallback = false;
            _clientAwaitingPunch = false;
            _clientPunchSent = false;
            Role = NetworkRole.Host;

            if (_net == null || !_net.IsRunning)
            {
                try
                {
                    ConfigureNetManager();
                    if (!_net.Start(0))
                    {
                        error = "No se pudo abrir socket UDP para migracion.";
                        Stop();
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Stop();
                    return false;
                }
            }

            if (_relayPeer != null && _relayPeer.ConnectionState == ConnectionState.Connected)
            {
                NetDataWriter w = new NetDataWriter();
                w.Put(RelayProtocol.MsgClaimRoomHost);
                w.Put(_roomCode);
                _relayPeer.Send(w, DeliveryMethod.ReliableOrdered);
                return true;
            }

            if (_relayEndPoint == null && !string.IsNullOrEmpty(_relayHost))
            {
                try { _relayEndPoint = ResolveEndPoint(_relayHost, _relayPort > 0 ? _relayPort : 27016); }
                catch (Exception ex) { error = ex.Message; return false; }
            }

            if (_relayEndPoint != null)
            {
                _relayPeer = _net.Connect(_relayEndPoint, RelayProtocol.RelayConnectionKey);
                return _relayPeer != null;
            }

            error = "Sin endpoint de relay para reclamar sala.";
            return false;
        }

        public void Stop()
        {
            Role = NetworkRole.Offline;
            if (_net != null)
            {
                try { _net.Stop(); }
                catch { }
                _net = null;
            }
            _directServerPeer = null;
            _relayPeer = null;
            _relayEndPoint = null;
            _peersById.Clear();
            _netPeerIdToSrmpId.Clear();
            _relayedPeerIds.Clear();
            _chunkAssemblies.Clear();
            _events.Clear();
            _nextPeerId = 2;
            _onlineMode = false;
            _usingRelayFallback = false;
            _clientAwaitingPunch = false;
            _clientPunchSent = false;
            _roomCode = "";
            _myRelayClientId = 0;
        }

        public void SendToServer(PacketType type, byte[] payload, bool reliable)
        {
            if (Role != NetworkRole.Client || _net == null) return;
            DeliveryMethod method = ResolveMethod(type, reliable);
            byte[] safePayload = payload ?? new byte[0];

            if (_usingRelayFallback && _relayPeer != null && _relayPeer.ConnectionState == ConnectionState.Connected)
            {
                SendFramesViaRelay(_relayPeer, RelayProtocol.MsgRelayDataToHost, 0, type, safePayload, method);
                return;
            }

            if (_directServerPeer != null && _directServerPeer.ConnectionState == ConnectionState.Connected)
            {
                SendFramesToPeer(_directServerPeer, type, safePayload, method);
            }
        }

        public void SendToPeer(int peerId, PacketType type, byte[] payload, bool reliable)
        {
            if (Role != NetworkRole.Host || _net == null) return;
            DeliveryMethod method = ResolveMethod(type, reliable);
            byte[] safePayload = payload ?? new byte[0];

            if (_relayedPeerIds.Contains(peerId))
            {
                if (_relayPeer != null && _relayPeer.ConnectionState == ConnectionState.Connected)
                {
                    SendFramesViaRelay(_relayPeer, RelayProtocol.MsgRelayDataToClient, peerId - RelayPeerIdOffset, type, safePayload, method);
                }
                return;
            }

            NetPeer peer;
            if (_peersById.TryGetValue(peerId, out peer) && peer != null && peer.ConnectionState == ConnectionState.Connected)
            {
                SendFramesToPeer(peer, type, safePayload, method);
            }
        }

        public void Broadcast(PacketType type, byte[] payload, int exceptPeerId, bool reliable)
        {
            if (Role != NetworkRole.Host || _net == null) return;
            DeliveryMethod method = ResolveMethod(type, reliable);
            byte[] safePayload = payload ?? new byte[0];

            foreach (KeyValuePair<int, NetPeer> kv in _peersById)
            {
                if (kv.Key == exceptPeerId) continue;
                if (kv.Value != null && kv.Value.ConnectionState == ConnectionState.Connected)
                {
                    SendFramesToPeer(kv.Value, type, safePayload, method);
                }
            }

            if (_relayedPeerIds.Count > 0 && _relayPeer != null && _relayPeer.ConnectionState == ConnectionState.Connected)
            {
                if (exceptPeerId >= RelayPeerIdOffset)
                {
                    foreach (int rId in _relayedPeerIds)
                    {
                        if (rId == exceptPeerId) continue;
                        SendFramesViaRelay(_relayPeer, RelayProtocol.MsgRelayDataToClient, rId - RelayPeerIdOffset, type, safePayload, method);
                    }
                }
                else
                {
                    SendFramesViaRelay(_relayPeer, RelayProtocol.MsgRelayBroadcastToClients, 0, type, safePayload, method);
                }
            }
        }

        public void DisconnectPeer(int peerId)
        {
            if (Role != NetworkRole.Host || _net == null) return;

            if (_relayedPeerIds.Remove(peerId))
            {
                if (_relayPeer != null && _relayPeer.ConnectionState == ConnectionState.Connected)
                {
                    NetDataWriter w = new NetDataWriter();
                    w.Put(RelayProtocol.MsgDisconnectRelayPeer);
                    w.Put(peerId - RelayPeerIdOffset);
                    _relayPeer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                ClearChunksForPeer(peerId);
                return;
            }

            NetPeer peer;
            if (_peersById.TryGetValue(peerId, out peer) && peer != null)
            {
                _net.DisconnectPeer(peer);
            }
        }

        public void DrainEvents(List<TransportEvent> output)
        {
            output.Clear();
            if (_net == null) return;

            _net.PollEvents();
            _net.NatPunchModule.PollEvents();

            float now = UnityEngine.Time.realtimeSinceStartup;

            if (_onlineMode && _relayPeer != null && _relayPeer.ConnectionState == ConnectionState.Connected && now >= _nextHeartbeatTime)
            {
                _nextHeartbeatTime = now + RelayHeartbeatSeconds;
                NetDataWriter hb = new NetDataWriter();
                hb.Put(RelayProtocol.MsgHeartbeat);
                hb.Put(_roomCode ?? "");
                _relayPeer.Send(hb, DeliveryMethod.Unreliable);
            }

            if (Role == NetworkRole.Client && _onlineMode && _clientAwaitingPunch && !_usingRelayFallback)
            {
                if (_directServerPeer != null && _directServerPeer.ConnectionState == ConnectionState.Connected)
                {
                    _clientAwaitingPunch = false;
                }
                else if ((now - _punchStartTime) >= PunchTimeoutSeconds)
                {
                    ActivateClientRelayFallback();
                }
            }

            while (_events.Count > 0)
            {
                output.Add(_events.Dequeue());
            }
        }

        private void ActivateClientRelayFallback()
        {
            _clientAwaitingPunch = false;
            _usingRelayFallback = true;
            if (_directServerPeer != null && _net != null)
            {
                try { _net.DisconnectPeer(_directServerPeer); }
                catch { }
                _directServerPeer = null;
            }

            if (_relayPeer == null || _relayPeer.ConnectionState != ConnectionState.Connected)
            {
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientDisconnected,
                    Message = "NAT bloqueado y sin conexion con el relay."
                });
                return;
            }

            NetDataWriter w = new NetDataWriter();
            w.Put(RelayProtocol.MsgActivateRelay);
            w.Put(_roomCode);
            _relayPeer.Send(w, DeliveryMethod.ReliableOrdered);

            _events.Enqueue(new TransportEvent
            {
                Kind = TransportEvent.EventKind.ClientConnected,
                Message = "Conectado via Relay (" + _roomCode + ")"
            });
        }

        private static IPEndPoint ResolveEndPoint(string host, int port)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip))
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                for (int i = 0; i < addrs.Length; i++)
                {
                    if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                    {
                        ip = addrs[i];
                        break;
                    }
                }
                if (ip == null && addrs.Length > 0) ip = addrs[0];
            }
            if (ip == null) throw new Exception("No se pudo resolver " + host);
            return new IPEndPoint(ip, port);
        }

        private static DeliveryMethod ResolveMethod(PacketType type, bool reliable)
        {
            if (reliable) return DeliveryMethod.ReliableOrdered;
            if (type == PacketType.PlayerTransform) return DeliveryMethod.Sequenced;
            return DeliveryMethod.Unreliable;
        }

        private static byte GetChannel(DeliveryMethod method)
        {
            // LiteNetLib already separates DeliveryMethod sub-queues per channel index;
            // keep channel 0 so peers with default ChannelsCount=1 never reject Sequenced packets.
            return 0;
        }

        private void SendFramesToPeer(NetPeer peer, PacketType type, byte[] payload, DeliveryMethod method)
        {
            if (payload.Length <= MaxChunkPayload)
            {
                if (method == DeliveryMethod.Unreliable || method == DeliveryMethod.Sequenced || method == DeliveryMethod.ReliableSequenced)
                {
                    int maxSingle = peer.GetMaxSinglePacketSize(method);
                    if (payload.Length + 2 > maxSingle)
                    {
                        method = DeliveryMethod.ReliableUnordered;
                    }
                }
                NetDataWriter w = new NetDataWriter(false, payload.Length + 2);
                w.Put((byte)0);
                w.Put((byte)type);
                w.Put(payload);
                peer.Send(w, GetChannel(method), method);
                return;
            }

            int msgId = Interlocked.Increment(ref _nextMsgId);
            int totalChunks = (payload.Length + MaxChunkPayload - 1) / MaxChunkPayload;
            for (int c = 0; c < totalChunks; c++)
            {
                int offset = c * MaxChunkPayload;
                int len = Math.Min(MaxChunkPayload, payload.Length - offset);
                NetDataWriter w = new NetDataWriter(false, len + 16);
                w.Put((byte)1);
                w.Put((byte)type);
                w.Put(msgId);
                w.Put((ushort)c);
                w.Put((ushort)totalChunks);
                w.Put(payload.Length);
                w.Put(payload, offset, len);
                peer.Send(w, 0, DeliveryMethod.ReliableOrdered);
            }
        }

        private void SendFramesViaRelay(NetPeer relayPeer, byte relayMsgType, int targetClientId, PacketType type, byte[] payload, DeliveryMethod method)
        {
            if (payload.Length <= MaxChunkPayload)
            {
                if (method == DeliveryMethod.Unreliable || method == DeliveryMethod.Sequenced || method == DeliveryMethod.ReliableSequenced)
                {
                    int maxSingle = relayPeer.GetMaxSinglePacketSize(method);
                    if (payload.Length + 8 > maxSingle)
                    {
                        method = DeliveryMethod.ReliableUnordered;
                    }
                }
                byte dmByte = (byte)method;
                NetDataWriter w = new NetDataWriter(false, payload.Length + 12);
                w.Put(relayMsgType);
                if (relayMsgType == RelayProtocol.MsgRelayDataToClient) w.Put(targetClientId);
                w.Put(dmByte);
                w.Put((byte)0);
                w.Put((byte)type);
                w.Put(payload);
                relayPeer.Send(w, GetChannel(method), method);
                return;
            }

            int msgId = Interlocked.Increment(ref _nextMsgId);
            int totalChunks = (payload.Length + MaxChunkPayload - 1) / MaxChunkPayload;
            for (int c = 0; c < totalChunks; c++)
            {
                int offset = c * MaxChunkPayload;
                int len = Math.Min(MaxChunkPayload, payload.Length - offset);
                NetDataWriter w = new NetDataWriter(false, len + 24);
                w.Put(relayMsgType);
                if (relayMsgType == RelayProtocol.MsgRelayDataToClient) w.Put(targetClientId);
                w.Put((byte)DeliveryMethod.ReliableOrdered);
                w.Put((byte)1);
                w.Put((byte)type);
                w.Put(msgId);
                w.Put((ushort)c);
                w.Put((ushort)totalChunks);
                w.Put(payload.Length);
                w.Put(payload, offset, len);
                relayPeer.Send(w, 0, DeliveryMethod.ReliableOrdered);
            }
        }

        private void OnConnectionRequest(ConnectionRequest request)
        {
            if (Role != NetworkRole.Host)
            {
                request.Reject();
                return;
            }
            request.AcceptIfKey(RelayProtocol.GameConnectionKey);
        }

        private void OnPeerConnected(NetPeer peer)
        {
            if (peer == _relayPeer)
            {
                HandleRelayServerConnected(peer);
                return;
            }

            if (Role == NetworkRole.Host)
            {
                int srmpPeerId = _nextPeerId++;
                _peersById[srmpPeerId] = peer;
                _netPeerIdToSrmpId[peer.Id] = srmpPeerId;
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.PeerConnected,
                    PeerId = srmpPeerId
                });
            }
            else if (Role == NetworkRole.Client)
            {
                if (_directServerPeer != null && _directServerPeer != peer && _directServerPeer.ConnectionState == ConnectionState.Connected)
                {
                    try { _net.DisconnectPeer(peer); }
                    catch { }
                    return;
                }
                _directServerPeer = peer;
                _clientAwaitingPunch = false;
                _usingRelayFallback = false;
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.ClientConnected
                });
            }
        }

        private void HandleRelayServerConnected(NetPeer relayPeer)
        {
            _nextHeartbeatTime = UnityEngine.Time.realtimeSinceStartup + RelayHeartbeatSeconds;
            if (Role == NetworkRole.Host)
            {
                NetDataWriter w = new NetDataWriter();
                w.Put(string.IsNullOrEmpty(_roomCode) ? RelayProtocol.MsgCreateRoom : RelayProtocol.MsgClaimRoomHost);
                w.Put(_roomCode ?? "");
                relayPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            else if (Role == NetworkRole.Client)
            {
                NetDataWriter w = new NetDataWriter();
                w.Put(RelayProtocol.MsgJoinRoom);
                w.Put(_roomCode);
                relayPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (peer == _relayPeer)
            {
                _relayPeer = null;
                if (_onlineMode && Role == NetworkRole.Client && (_usingRelayFallback || _clientAwaitingPunch))
                {
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.ClientDisconnected,
                        Message = "Desconectado del servidor de salas: " + disconnectInfo.Reason
                    });
                }
                else if (_onlineMode && Role == NetworkRole.Host)
                {
                    _roomCode = "";
                    if (_relayedPeerIds.Count > 0)
                    {
                        List<int> dropped = new List<int>(_relayedPeerIds);
                        _relayedPeerIds.Clear();
                        for (int i = 0; i < dropped.Count; i++)
                        {
                            int rPeerId = dropped[i];
                            ClearChunksForPeer(rPeerId);
                            _events.Enqueue(new TransportEvent
                            {
                                Kind = TransportEvent.EventKind.PeerDisconnected,
                                PeerId = rPeerId,
                                Message = "Conexion con el servidor de salas perdida."
                            });
                        }
                    }
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.Error,
                        Message = "Se perdio la conexion con el servidor de salas."
                    });
                }
                return;
            }

            if (Role == NetworkRole.Host)
            {
                int srmpPeerId;
                if (_netPeerIdToSrmpId.TryGetValue(peer.Id, out srmpPeerId))
                {
                    _netPeerIdToSrmpId.Remove(peer.Id);
                    _peersById.Remove(srmpPeerId);
                    ClearChunksForPeer(srmpPeerId);
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.PeerDisconnected,
                        PeerId = srmpPeerId,
                        Message = disconnectInfo.Reason.ToString()
                    });
                }
            }
            else if (Role == NetworkRole.Client && peer == _directServerPeer)
            {
                _directServerPeer = null;
                if (!_clientAwaitingPunch && !_usingRelayFallback)
                {
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.ClientDisconnected,
                        Message = "Desconectado del Host (" + disconnectInfo.Reason + ")."
                    });
                }
            }
        }

        private void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            _events.Enqueue(new TransportEvent
            {
                Kind = TransportEvent.EventKind.Error,
                Message = "UDP error: " + socketError
            });
        }

        private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            if (peer == _relayPeer)
            {
                HandleRelayControlOrDataPacket(reader);
                return;
            }

            int peerId = 0;
            if (Role == NetworkRole.Host)
            {
                if (!_netPeerIdToSrmpId.TryGetValue(peer.Id, out peerId)) return;
            }

            DecodeSrmpFrame(peerId, reader);
        }

        private void HandleRelayControlOrDataPacket(NetPacketReader reader)
        {
            if (reader.AvailableBytes < 1) return;
            byte msgType = reader.GetByte();

            switch (msgType)
            {
                case RelayProtocol.MsgRoomCreated:
                    {
                        _roomCode = reader.GetString();
                        if (_net != null && _relayEndPoint != null)
                        {
                            _net.NatPunchModule.SendNatIntroduceRequest(_relayEndPoint, "H:" + _roomCode);
                        }
                        _events.Enqueue(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.Error,
                            Message = "Sala online creada. Codigo: " + _roomCode
                        });
                    }
                    break;

                case RelayProtocol.MsgRoomFound:
                    {
                        _roomCode = reader.GetString();
                        _myRelayClientId = reader.GetInt();
                        _clientAwaitingPunch = true;
                        _clientPunchSent = false;
                        _punchStartTime = UnityEngine.Time.realtimeSinceStartup;
                        if (_net != null && _relayEndPoint != null)
                        {
                            _net.NatPunchModule.SendNatIntroduceRequest(_relayEndPoint, "C:" + _roomCode + ":" + _myRelayClientId);
                        }
                    }
                    break;

                case RelayProtocol.MsgJoinError:
                    {
                        string reason = reader.GetString();
                        _clientAwaitingPunch = false;
                        _events.Enqueue(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.ClientDisconnected,
                            Message = reason
                        });
                    }
                    break;

                case RelayProtocol.MsgRelayPeerConnected:
                    if (Role == NetworkRole.Host)
                    {
                        int relayClientId = reader.GetInt();
                        int srmpPeerId = RelayPeerIdOffset + relayClientId;
                        if (_relayedPeerIds.Add(srmpPeerId))
                        {
                            _events.Enqueue(new TransportEvent
                            {
                                Kind = TransportEvent.EventKind.PeerConnected,
                                PeerId = srmpPeerId
                            });
                        }
                    }
                    break;

                case RelayProtocol.MsgRelayPeerDisconnected:
                    if (Role == NetworkRole.Host)
                    {
                        int relayClientId = reader.GetInt();
                        int srmpPeerId = RelayPeerIdOffset + relayClientId;
                        if (_relayedPeerIds.Remove(srmpPeerId))
                        {
                            ClearChunksForPeer(srmpPeerId);
                            _events.Enqueue(new TransportEvent
                            {
                                Kind = TransportEvent.EventKind.PeerDisconnected,
                                PeerId = srmpPeerId,
                                Message = "Relay peer disconnected"
                            });
                        }
                    }
                    break;

                case RelayProtocol.MsgRelayDataToHost:
                    if (Role == NetworkRole.Host)
                    {
                        int relayClientId = reader.GetInt();
                        int srmpPeerId = RelayPeerIdOffset + relayClientId;
                        if (_relayedPeerIds.Contains(srmpPeerId))
                        {
                            DecodeSrmpFrame(srmpPeerId, reader);
                        }
                    }
                    break;

                case RelayProtocol.MsgRelayDataToClient:
                    if (Role == NetworkRole.Client && _usingRelayFallback)
                    {
                        DecodeSrmpFrame(0, reader);
                    }
                    break;

                case RelayProtocol.MsgRoomClosed:
                    if (Role == NetworkRole.Client)
                    {
                        _clientAwaitingPunch = false;
                        _events.Enqueue(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.ClientDisconnected,
                            Message = "El Host cerro la sala."
                        });
                    }
                    break;

                case RelayProtocol.MsgHostMigrated:
                    if (Role == NetworkRole.Client)
                    {
                        bool hasNewHost = reader.GetBool();
                        string code = reader.GetString();
                        if (!hasNewHost)
                        {
                            if (_directServerPeer != null && _net != null)
                            {
                                try { _net.DisconnectPeer(_directServerPeer); }
                                catch { }
                                _directServerPeer = null;
                            }
                            _usingRelayFallback = false;
                            _clientAwaitingPunch = false;
                            _clientPunchSent = false;
                            _events.Enqueue(new TransportEvent
                            {
                                Kind = TransportEvent.EventKind.HostMigrated,
                                PeerId = 0,
                                Message = code
                            });
                        }
                        else
                        {
                            int clientId = reader.AvailableBytes >= 4 ? reader.GetInt() : _myRelayClientId;
                            _roomCode = code;
                            _myRelayClientId = clientId;
                            if (_directServerPeer != null && _net != null)
                            {
                                try { _net.DisconnectPeer(_directServerPeer); }
                                catch { }
                                _directServerPeer = null;
                            }
                            _usingRelayFallback = false;
                            _clientAwaitingPunch = true;
                            _clientPunchSent = false;
                            _punchStartTime = UnityEngine.Time.realtimeSinceStartup;
                            if (_net != null && _relayEndPoint != null)
                            {
                                _net.NatPunchModule.SendNatIntroduceRequest(_relayEndPoint, "C:" + _roomCode + ":" + _myRelayClientId);
                            }
                            _events.Enqueue(new TransportEvent
                            {
                                Kind = TransportEvent.EventKind.HostMigrated,
                                PeerId = 1,
                                Message = code
                            });
                        }
                    }
                    break;
            }
        }

        private void OnNatIntroductionSuccess(IPEndPoint targetEndPoint, NatAddressType type, string token)
        {
            if (_net == null || !_onlineMode) return;

            if (Role == NetworkRole.Host)
            {
                // Keep punch hole warm toward the client
                _net.SendUnconnectedMessage(new byte[] { 0x53, 0x52 }, targetEndPoint);
                return;
            }

            if (Role == NetworkRole.Client && _clientAwaitingPunch && !_usingRelayFallback)
            {
                if (!_clientPunchSent || _directServerPeer == null || _directServerPeer.ConnectionState != ConnectionState.Connected)
                {
                    if (_directServerPeer == null || !_directServerPeer.EndPoint.Equals(targetEndPoint))
                    {
                        _clientPunchSent = true;
                        NetPeer candidate = _net.Connect(targetEndPoint, RelayProtocol.GameConnectionKey);
                        if (_directServerPeer == null) _directServerPeer = candidate;
                    }
                }
            }
        }

        private void DecodeSrmpFrame(int peerId, NetPacketReader reader)
        {
            if (reader.AvailableBytes < 2) return;
            byte mode = reader.GetByte();
            PacketType pType = (PacketType)reader.GetByte();

            if (mode == 0)
            {
                byte[] payload = reader.GetRemainingBytes();
                _events.Enqueue(new TransportEvent
                {
                    Kind = TransportEvent.EventKind.PacketReceived,
                    PeerId = peerId,
                    Packet = new NetPacket(pType, peerId, payload)
                });
                return;
            }

            if (mode == 1)
            {
                if (reader.AvailableBytes < 12) return;
                int msgId = reader.GetInt();
                ushort chunkIdx = reader.GetUShort();
                ushort totalChunks = reader.GetUShort();
                int totalLen = reader.GetInt();

                if (totalChunks == 0 || chunkIdx >= totalChunks || totalLen <= 0 || totalLen > NetPacket.MaxPacketBytes)
                {
                    return;
                }

                long key = (((long)(uint)peerId) << 32) | (uint)msgId;
                ChunkAssembly asm;
                if (!_chunkAssemblies.TryGetValue(key, out asm))
                {
                    asm = new ChunkAssembly
                    {
                        Type = pType,
                        TotalChunks = totalChunks,
                        Buffer = new byte[totalLen],
                        Seen = new bool[totalChunks]
                    };
                    _chunkAssemblies[key] = asm;
                }

                if (asm.TotalChunks != totalChunks || asm.Buffer.Length != totalLen)
                {
                    _chunkAssemblies.Remove(key);
                    return;
                }

                int offset = chunkIdx * MaxChunkPayload;
                int remaining = reader.AvailableBytes;
                if (offset + remaining > asm.Buffer.Length)
                {
                    _chunkAssemblies.Remove(key);
                    return;
                }

                reader.GetBytes(asm.Buffer, offset, remaining);
                if (!asm.Seen[chunkIdx])
                {
                    asm.Seen[chunkIdx] = true;
                    asm.ReceivedChunks++;
                }

                if (asm.ReceivedChunks >= asm.TotalChunks)
                {
                    _chunkAssemblies.Remove(key);
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.PacketReceived,
                        PeerId = peerId,
                        Packet = new NetPacket(asm.Type, peerId, asm.Buffer)
                    });
                }
            }
        }

        private void ClearChunksForPeer(int peerId)
        {
            if (_chunkAssemblies.Count == 0) return;
            _cleanupChunkKeys.Clear();
            long prefix = ((long)(uint)peerId) << 32;
            long mask = unchecked((long)0xFFFFFFFF00000000L);
            foreach (KeyValuePair<long, ChunkAssembly> kv in _chunkAssemblies)
            {
                if ((kv.Key & mask) == prefix)
                {
                    _cleanupChunkKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < _cleanupChunkKeys.Count; i++)
            {
                _chunkAssemblies.Remove(_cleanupChunkKeys[i]);
            }
        }
    }
}
