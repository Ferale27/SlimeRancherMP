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
            public float CreatedAt;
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

        private sealed class PunchTarget
        {
            public IPEndPoint EndPoint;
            public float ExpiresAt;
        }

        private static readonly byte[] PunchMagicBytes = new byte[] { 0x53, 0x52, 0x4D, 0x50 }; // "SRMP"

        private readonly object _probeLock = new object();
        private bool _serverlessP2PMode;
        private bool _p2pProbeInProgress;
        private bool _p2pProbeReady;
        private P2PEndpointBundle _probedBundle;
        private P2PEndpointBundle _pendingHostBundle;
        private readonly List<PunchTarget> _hostPunchTargets = new List<PunchTarget>(8);
        private readonly List<IPEndPoint> _clientRaceTargets = new List<IPEndPoint>(4);
        private readonly List<NetPeer> _clientRacePeers = new List<NetPeer>(4);
        private bool _clientRacingP2P;
        private float _clientRaceDeadline;
        private float _nextPunchTickTime;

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
        public bool IsRunning { get { return Role != NetworkRole.Offline && (_p2pProbeInProgress || (_net != null && _net.IsRunning)); } }
        public bool IsOnlineRoomMode { get { return _onlineMode; } }
        public bool IsServerlessP2PMode { get { return _serverlessP2PMode; } }
        public string LocalP2PCode { get; private set; }
        public string LocalP2PDiagnosis { get; private set; }
        public P2PEndpointBundle LocalP2PBundle { get; private set; }
        public string RoomCode { get { return _roomCode; } }
        public bool IsUsingRelayFallback { get { return _usingRelayFallback; } }

        public string ConnectionSummary
        {
            get
            {
                if (_serverlessP2PMode)
                {
                    if (_p2pProbeInProgress) return "P2P (analizando...)";
                    return Role == NetworkRole.Host ? "P2P Directo (Host)" : "P2P Directo";
                }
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
            _net.ReuseAddress = true;
            _net.IPv6Enabled = NetManager.IPv6Support;
            _net.DisconnectTimeout = 15000;
            _net.PingInterval = 1500;
            _net.UpdateTime = 15;
            _net.ChannelsCount = 2;
            _net.NatPunchModule.Init(_natListener);
        }

        private bool StartNetSafe(int port)
        {
            if (_net.Start(port)) return true;
            if (_net.IPv6Enabled)
            {
                _net.IPv6Enabled = false;
                if (_net.Start(port)) return true;
            }
            return false;
        }

        public bool StartHost(int port, out string error)
        {
            Stop();
            error = null;
            _onlineMode = false;
            _serverlessP2PMode = false;
            _roomCode = "";

            try
            {
                ConfigureNetManager();
                if (!StartNetSafe(port))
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

        public bool StartServerlessP2PHost(int preferredPort, out string error)
        {
            Stop();
            error = null;
            _onlineMode = false;
            _serverlessP2PMode = true;
            _p2pProbeInProgress = true;
            _p2pProbeReady = false;
            _roomCode = "";
            LocalP2PCode = "";
            LocalP2PBundle = null;
            LocalP2PDiagnosis = "Analizando red (UPnP / STUN / IPv6 / VPN)...";
            Role = NetworkRole.Host;

            int portToProbe = (preferredPort > 0 && preferredPort <= 65535) ? preferredPort : 27015;
            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                P2PEndpointBundle bundle = NatTraversalHelper.ProbeEndpointsSync(portToProbe, true);
                lock (_probeLock)
                {
                    _probedBundle = bundle;
                    _p2pProbeReady = true;
                }
            });
            return true;
        }

        public bool ConnectServerlessP2P(string hostCode, out string error)
        {
            Stop();
            error = null;
            P2PEndpointBundle hostBundle;
            if (!P2PEndpointBundle.TryDecodeCode(hostCode, out hostBundle))
            {
                error = "Codigo P2P invalido (debe empezar por SRMP-).";
                return false;
            }

            List<IPEndPoint> cands = hostBundle.BuildCandidateEndPoints();
            if (cands.Count == 0)
            {
                error = "El codigo P2P no contiene ninguna direccion valida.";
                return false;
            }

            _onlineMode = false;
            _serverlessP2PMode = true;
            _p2pProbeInProgress = true;
            _p2pProbeReady = false;
            _pendingHostBundle = hostBundle;
            _roomCode = "";
            LocalP2PCode = "";
            LocalP2PBundle = null;
            LocalP2PDiagnosis = "Analizando red y abriendo puerto local P2P...";
            Role = NetworkRole.Client;

            ThreadPool.QueueUserWorkItem(delegate (object state)
            {
                P2PEndpointBundle localBundle = NatTraversalHelper.ProbeEndpointsSync(0, false);
                lock (_probeLock)
                {
                    _probedBundle = localBundle;
                    _p2pProbeReady = true;
                }
            });
            return true;
        }

        public bool AddServerlessClientPunchCode(string clientCode, out string message)
        {
            message = null;
            if (Role != NetworkRole.Host || _net == null || !_net.IsRunning)
            {
                message = "Primero crea un Host P2P activo.";
                return false;
            }
            P2PEndpointBundle clientBundle;
            if (!P2PEndpointBundle.TryDecodeCode(clientCode, out clientBundle))
            {
                message = "Codigo de respuesta del cliente invalido.";
                return false;
            }

            List<IPEndPoint> targets = clientBundle.BuildCandidateEndPoints();
            if (targets.Count == 0)
            {
                message = "El codigo del cliente no tiene direcciones validas.";
                return false;
            }

            float expires = UnityEngine.Time.realtimeSinceStartup + 20.0f;
            int added = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                IPEndPoint ep = targets[i];
                if (ep.AddressFamily == AddressFamily.InterNetworkV6 && !_net.IPv6Enabled) continue;
                _hostPunchTargets.Add(new PunchTarget { EndPoint = ep, ExpiresAt = expires });
                try { _net.SendUnconnectedMessage(PunchMagicBytes, ep); } catch { }
                added++;
            }

            _nextPunchTickTime = UnityEngine.Time.realtimeSinceStartup + 0.25f;
            message = "Abriendo paso UDP (Hole Punching) hacia " + added + " endpoint(s) durante 20s...";
            return added > 0;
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
                if (!StartNetSafe(0))
                {
                    error = "No se pudo iniciar socket UDP cliente.";
                    Stop();
                    return false;
                }

                Role = NetworkRole.Client;
                _serverlessP2PMode = false;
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
            bool wasHost = Role == NetworkRole.Host;
            bool wasServerless = _serverlessP2PMode;
            Role = NetworkRole.Offline;
            if (_net != null)
            {
                try { _net.Stop(); }
                catch { }
                _net = null;
            }
            if (wasHost && wasServerless)
            {
                NatTraversalHelper.CleanupUpnpMappingAsync();
            }
            lock (_probeLock)
            {
                _p2pProbeInProgress = false;
                _p2pProbeReady = false;
                _probedBundle = null;
            }
            _pendingHostBundle = null;
            _hostPunchTargets.Clear();
            _clientRaceTargets.Clear();
            _clientRacePeers.Clear();
            _clientRacingP2P = false;
            _serverlessP2PMode = false;
            LocalP2PCode = "";
            LocalP2PDiagnosis = "";
            LocalP2PBundle = null;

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
            float now = UnityEngine.Time.realtimeSinceStartup;

            if (_p2pProbeInProgress)
            {
                P2PEndpointBundle readyBundle = null;
                lock (_probeLock)
                {
                    if (_p2pProbeReady)
                    {
                        readyBundle = _probedBundle;
                        _probedBundle = null;
                        _p2pProbeReady = false;
                        _p2pProbeInProgress = false;
                    }
                }
                if (readyBundle != null)
                {
                    CompleteServerlessP2PProbe(readyBundle, now);
                }
            }

            if (_net != null)
            {
                _net.PollEvents();
                _net.NatPunchModule.PollEvents();

                if (_serverlessP2PMode && Role == NetworkRole.Host && _hostPunchTargets.Count > 0 && now >= _nextPunchTickTime)
                {
                    _nextPunchTickTime = now + 0.25f;
                    for (int i = _hostPunchTargets.Count - 1; i >= 0; i--)
                    {
                        if (now >= _hostPunchTargets[i].ExpiresAt)
                        {
                            _hostPunchTargets.RemoveAt(i);
                            continue;
                        }
                        try { _net.SendUnconnectedMessage(PunchMagicBytes, _hostPunchTargets[i].EndPoint); } catch { }
                    }
                }

                if (_serverlessP2PMode && Role == NetworkRole.Client && _clientRacingP2P)
                {
                    if (_directServerPeer != null && _directServerPeer.ConnectionState == ConnectionState.Connected)
                    {
                        _clientRacingP2P = false;
                    }
                    else if (now >= _clientRaceDeadline)
                    {
                        _clientRacingP2P = false;
                        _events.Enqueue(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.ClientDisconnected,
                            Message = "Tiempo agotado en P2P directo. Si ambos teneis CGNAT simetrico sin IPv6, usad Steam o Radmin VPN/Tailscale."
                        });
                    }
                    else if (now >= _nextPunchTickTime)
                    {
                        _nextPunchTickTime = now + 0.45f;
                        TickServerlessClientRace();
                    }
                }
            }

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

        private void CompleteServerlessP2PProbe(P2PEndpointBundle bundle, float now)
        {
            if (Role == NetworkRole.Offline) return;

            LocalP2PBundle = bundle;
            LocalP2PCode = bundle.EncodeCode();
            LocalP2PDiagnosis = bundle.Diagnosis;

            try
            {
                ConfigureNetManager();
                int bindPort = bundle.LocalPort > 0 ? bundle.LocalPort : (Role == NetworkRole.Host ? 27015 : 0);
                if (!StartNetSafe(bindPort))
                {
                    if (!StartNetSafe(0))
                    {
                        _events.Enqueue(new TransportEvent
                        {
                            Kind = Role == NetworkRole.Client ? TransportEvent.EventKind.ClientDisconnected : TransportEvent.EventKind.Error,
                            Message = "No se pudo abrir el socket UDP local para P2P."
                        });
                        return;
                    }
                }

                if (Role == NetworkRole.Host)
                {
                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.Error,
                        Message = "Host P2P listo! " + bundle.Diagnosis
                    });
                }
                else if (Role == NetworkRole.Client && _pendingHostBundle != null)
                {
                    _clientRaceTargets.Clear();
                    _clientRacePeers.Clear();
                    List<IPEndPoint> cands = _pendingHostBundle.BuildCandidateEndPoints();
                    for (int i = 0; i < cands.Count; i++)
                    {
                        if (cands[i].AddressFamily == AddressFamily.InterNetworkV6 && !_net.IPv6Enabled) continue;
                        _clientRaceTargets.Add(cands[i]);
                    }

                    if (_clientRaceTargets.Count == 0)
                    {
                        _events.Enqueue(new TransportEvent
                        {
                            Kind = TransportEvent.EventKind.ClientDisconnected,
                            Message = "No hay direcciones compatibles (IPv4/IPv6) en el codigo del Host."
                        });
                        return;
                    }

                    _clientRacingP2P = true;
                    _clientRaceDeadline = now + 35.0f;
                    _nextPunchTickTime = now;
                    TickServerlessClientRace();

                    _events.Enqueue(new TransportEvent
                    {
                        Kind = TransportEvent.EventKind.Error,
                        Message = "Conectando P2P (" + _clientRaceTargets.Count + " rutas)... Si el Host tiene CGNAT, pasale tu Codigo de Respuesta."
                    });
                }
            }
            catch (Exception ex)
            {
                _events.Enqueue(new TransportEvent
                {
                    Kind = Role == NetworkRole.Client ? TransportEvent.EventKind.ClientDisconnected : TransportEvent.EventKind.Error,
                    Message = "Error iniciando P2P directo: " + ex.Message
                });
            }
        }

        private void TickServerlessClientRace()
        {
            if (_net == null || !_clientRacingP2P) return;

            for (int i = _clientRacePeers.Count - 1; i >= 0; i--)
            {
                if (_clientRacePeers[i] == null || _clientRacePeers[i].ConnectionState == ConnectionState.Disconnected)
                {
                    _clientRacePeers.RemoveAt(i);
                }
            }

            for (int i = 0; i < _clientRaceTargets.Count; i++)
            {
                IPEndPoint target = _clientRaceTargets[i];
                try { _net.SendUnconnectedMessage(PunchMagicBytes, target); } catch { }

                bool alreadyTrying = false;
                for (int p = 0; p < _clientRacePeers.Count; p++)
                {
                    if (_clientRacePeers[p].EndPoint.Equals(target))
                    {
                        alreadyTrying = true;
                        break;
                    }
                }
                if (!alreadyTrying)
                {
                    try
                    {
                        NetPeer attempt = _net.Connect(target, RelayProtocol.GameConnectionKey);
                        if (attempt != null) _clientRacePeers.Add(attempt);
                    }
                    catch { }
                }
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
            for (int i = 0; i < _clientRacePeers.Count; i++)
            {
                NetPeer other = _clientRacePeers[i];
                if (other != null && _net != null && other.ConnectionState != ConnectionState.Disconnected)
                {
                    try { _net.DisconnectPeer(other); }
                    catch { }
                }
            }
            _clientRacePeers.Clear();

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
            if (payload.Length > NetPacket.MaxPacketBytes)
            {
                if (Plugin.Log != null) Plugin.Log.LogWarning("[SRMP] Paquete UDP descartado por exceder MaxPacketBytes: " + payload.Length);
                return;
            }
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
            if (payload.Length > NetPacket.MaxPacketBytes)
            {
                if (Plugin.Log != null) Plugin.Log.LogWarning("[SRMP] Paquete Relay descartado por exceder MaxPacketBytes: " + payload.Length);
                return;
            }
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
                if (_usingRelayFallback)
                {
                    // Already fell back to Relay; reject late NAT punch peers to prevent duplicate ClientConnected/reload
                    try { _net.DisconnectPeer(peer); }
                    catch { }
                    return;
                }
                if (_directServerPeer != null && _directServerPeer != peer && _directServerPeer.ConnectionState == ConnectionState.Connected)
                {
                    try { _net.DisconnectPeer(peer); }
                    catch { }
                    return;
                }
                _directServerPeer = peer;
                _clientAwaitingPunch = false;
                _clientRacingP2P = false;
                _usingRelayFallback = false;
                for (int i = 0; i < _clientRacePeers.Count; i++)
                {
                    NetPeer other = _clientRacePeers[i];
                    if (other != null && other != peer && other.ConnectionState != ConnectionState.Disconnected)
                    {
                        try { _net.DisconnectPeer(other); } catch { }
                    }
                }
                _clientRacePeers.Clear();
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
                            ClearChunksForPeer(0);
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
                            ClearChunksForPeer(0);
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
                        if (candidate != null)
                        {
                            if (_directServerPeer == null) _directServerPeer = candidate;
                            else _clientRacePeers.Add(candidate);
                        }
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
                    float nowChunk = UnityEngine.Time.realtimeSinceStartup;
                    if (_chunkAssemblies.Count >= 64)
                    {
                        _cleanupChunkKeys.Clear();
                        foreach (KeyValuePair<long, ChunkAssembly> kv in _chunkAssemblies)
                        {
                            if ((nowChunk - kv.Value.CreatedAt) > 20f) _cleanupChunkKeys.Add(kv.Key);
                        }
                        for (int i = 0; i < _cleanupChunkKeys.Count; i++) _chunkAssemblies.Remove(_cleanupChunkKeys[i]);
                        if (_chunkAssemblies.Count >= 64) return;
                    }
                    asm = new ChunkAssembly
                    {
                        Type = pType,
                        TotalChunks = totalChunks,
                        Buffer = new byte[totalLen],
                        Seen = new bool[totalChunks],
                        CreatedAt = nowChunk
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
