using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SlimeRancherMP.RelayServer
{
    internal static class RelayProtocol
    {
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

    internal sealed class ClientSession
    {
        public int ClientId;
        public NetPeer Peer;
        public string RoomCode;
        public bool RelayActive;
    }

    internal sealed class RoomState
    {
        public string Code;
        public NetPeer HostPeer;
        public IPEndPoint HostInternal;
        public IPEndPoint HostExternal;
        public int NextClientId = 1;
        public DateTime LastActivityUtc = DateTime.UtcNow;
        public DateTime? HostDisconnectedAtUtc;
        public readonly Dictionary<int, ClientSession> ClientsById = new Dictionary<int, ClientSession>();
    }

    internal static class Program
    {
        private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        private static readonly Dictionary<string, RoomState> RoomsByCode = new Dictionary<string, RoomState>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<int, RoomState> RoomsByHostPeerId = new Dictionary<int, RoomState>();
        private static readonly Dictionary<int, ClientSession> ClientsByPeerId = new Dictionary<int, ClientSession>();
        private static readonly Random Rng = new Random();

        private static NetManager _net;

        private static readonly object CloudLock = new object();
        private static HttpListener _cloudListener;
        private static string _cloudDir;

        private static void Main(string[] args)
        {
            int port = 27016;
            int cloudPort = 27017;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase))
                {
                    int parsed;
                    if (int.TryParse(args[i + 1], out parsed) && parsed > 0 && parsed <= 65535)
                    {
                        port = parsed;
                    }
                }
                else if (string.Equals(args[i], "--cloud-port", StringComparison.OrdinalIgnoreCase))
                {
                    int parsedCloud;
                    if (int.TryParse(args[i + 1], out parsedCloud) && parsedCloud >= 0 && parsedCloud <= 65535)
                    {
                        cloudPort = parsedCloud;
                    }
                }
            }

            EventBasedNetListener listener = new EventBasedNetListener();
            EventBasedNatPunchListener natListener = new EventBasedNatPunchListener();

            listener.ConnectionRequestEvent += delegate (ConnectionRequest req)
            {
                req.AcceptIfKey(RelayProtocol.RelayConnectionKey);
            };
            listener.PeerDisconnectedEvent += OnPeerDisconnected;
            listener.NetworkReceiveEvent += OnNetworkReceive;

            natListener.NatIntroductionRequest += OnNatIntroductionRequest;

            _net = new NetManager(listener);
            _net.NatPunchEnabled = true;
            _net.UnconnectedMessagesEnabled = true;
            _net.AutoRecycle = true;
            _net.IPv6Enabled = false;
            _net.DisconnectTimeout = 20000;
            _net.ChannelsCount = 2;
            _net.NatPunchModule.Init(natListener);

            if (!_net.Start(port))
            {
                Console.Error.WriteLine("[SRMP Relay] No se pudo abrir el puerto UDP " + port);
                Environment.ExitCode = 1;
                return;
            }

            Console.WriteLine("[SRMP Relay] Escuchando en UDP :" + port + " (NAT Punchthrough + Relay + Migracion de Host)");
            if (cloudPort > 0)
            {
                StartCloudHttpServer(cloudPort);
            }

            bool running = true;
            Console.CancelKeyPress += delegate (object s, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                running = false;
            };

            DateTime nextCleanup = DateTime.UtcNow.AddSeconds(3);
            while (running)
            {
                _net.PollEvents();
                _net.NatPunchModule.PollEvents();

                if (DateTime.UtcNow >= nextCleanup)
                {
                    nextCleanup = DateTime.UtcNow.AddSeconds(3);
                    CleanupStaleRooms();
                }

                Thread.Sleep(10);
            }

            StopCloudHttpServer();
            _net.Stop();
        }

        private static void OnNatIntroductionRequest(IPEndPoint localEndPoint, IPEndPoint remoteEndPoint, string token)
        {
            if (string.IsNullOrEmpty(token)) return;
            if (token.StartsWith("H:", StringComparison.Ordinal))
            {
                string code = token.Substring(2).Trim().ToUpperInvariant();
                RoomState room;
                if (RoomsByCode.TryGetValue(code, out room))
                {
                    room.HostInternal = localEndPoint;
                    room.HostExternal = remoteEndPoint;
                    room.LastActivityUtc = DateTime.UtcNow;
                }
                return;
            }

            if (token.StartsWith("C:", StringComparison.Ordinal))
            {
                string[] parts = token.Split(':');
                if (parts.Length < 2) return;
                string code = parts[1].Trim().ToUpperInvariant();
                RoomState room;
                if (RoomsByCode.TryGetValue(code, out room) && room.HostInternal != null && room.HostExternal != null)
                {
                    _net.NatPunchModule.NatIntroduce(
                        room.HostInternal,
                        room.HostExternal,
                        localEndPoint,
                        remoteEndPoint,
                        room.Code);
                }
            }
        }

        private static bool TryReadSafeString(NetPacketReader reader, out string value)
        {
            value = string.Empty;
            if (reader.AvailableBytes < 2) return false;
            try
            {
                value = reader.GetString();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsValidDeliveryMethod(byte raw, out DeliveryMethod dm)
        {
            switch ((DeliveryMethod)raw)
            {
                case DeliveryMethod.Unreliable:
                case DeliveryMethod.ReliableUnordered:
                case DeliveryMethod.Sequenced:
                case DeliveryMethod.ReliableOrdered:
                case DeliveryMethod.ReliableSequenced:
                    dm = (DeliveryMethod)raw;
                    return true;
                default:
                    dm = DeliveryMethod.ReliableOrdered;
                    return false;
            }
        }

        private static void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            try
            {
                if (reader.AvailableBytes < 1) return;
                byte msgType = reader.GetByte();

                switch (msgType)
                {
                    case RelayProtocol.MsgCreateRoom:
                        {
                            string requested = string.Empty;
                            if (reader.AvailableBytes >= 2) TryReadSafeString(reader, out requested);
                            HandleCreateRoom(peer, requested);
                        }
                        break;

                    case RelayProtocol.MsgJoinRoom:
                        {
                            string code;
                            if (!TryReadSafeString(reader, out code)) return;
                            HandleJoinRoom(peer, code);
                        }
                        break;

                    case RelayProtocol.MsgActivateRelay:
                        {
                            string code;
                            if (!TryReadSafeString(reader, out code)) return;
                            HandleActivateRelay(peer, code);
                        }
                        break;

                    case RelayProtocol.MsgRelayDataToHost:
                        HandleRelayDataToHost(peer, reader);
                        break;

                    case RelayProtocol.MsgRelayDataToClient:
                        HandleRelayDataToClient(peer, reader);
                        break;

                    case RelayProtocol.MsgRelayBroadcastToClients:
                        HandleRelayBroadcast(peer, reader);
                        break;

                    case RelayProtocol.MsgDisconnectRelayPeer:
                        {
                            if (reader.AvailableBytes < 4) return;
                            int clientId = reader.GetInt();
                            RoomState room;
                            if (RoomsByHostPeerId.TryGetValue(peer.Id, out room))
                            {
                                ClientSession cs;
                                if (room.ClientsById.TryGetValue(clientId, out cs))
                                {
                                    room.ClientsById.Remove(clientId);
                                    if (cs.Peer != null)
                                    {
                                        ClientsByPeerId.Remove(cs.Peer.Id);
                                        _net.DisconnectPeer(cs.Peer);
                                    }
                                }
                            }
                        }
                        break;

                    case RelayProtocol.MsgHeartbeat:
                        {
                            RoomState room;
                            if (RoomsByHostPeerId.TryGetValue(peer.Id, out room))
                            {
                                room.LastActivityUtc = DateTime.UtcNow;
                            }
                        }
                        break;

                    case RelayProtocol.MsgClaimRoomHost:
                        {
                            string code = string.Empty;
                            if (reader.AvailableBytes >= 2) TryReadSafeString(reader, out code);
                            HandleClaimRoomHost(peer, code);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SRMP Relay] Paquete malformado de " + (peer != null ? peer.EndPoint.ToString() : "?") + ": " + ex.Message);
            }
        }

        private static void HandleClaimRoomHost(NetPeer candidatePeer, string roomCode)
        {
            string norm = (roomCode ?? "").Trim().ToUpperInvariant();
            RoomState room;
            if (string.IsNullOrEmpty(norm) || !RoomsByCode.TryGetValue(norm, out room))
            {
                HandleCreateRoom(candidatePeer, norm);
                return;
            }

            // Only allow takeover when previous host is gone AND claimant is already an active member of this room
            if (room.HostPeer != null && room.HostPeer != candidatePeer && room.HostPeer.ConnectionState == ConnectionState.Connected)
            {
                return;
            }

            ClientSession cs;
            if (!ClientsByPeerId.TryGetValue(candidatePeer.Id, out cs) || !string.Equals(cs.RoomCode, room.Code, StringComparison.Ordinal))
            {
                return;
            }
            ClientsByPeerId.Remove(candidatePeer.Id);
            room.ClientsById.Remove(cs.ClientId);

            room.HostPeer = candidatePeer;
            room.HostInternal = null;
            room.HostExternal = null;
            room.HostDisconnectedAtUtc = null;
            room.LastActivityUtc = DateTime.UtcNow;
            RoomsByHostPeerId[candidatePeer.Id] = room;

            NetDataWriter created = new NetDataWriter();
            created.Put(RelayProtocol.MsgRoomCreated);
            created.Put(room.Code);
            candidatePeer.Send(created, DeliveryMethod.ReliableOrdered);

            foreach (KeyValuePair<int, ClientSession> kv in room.ClientsById)
            {
                ClientSession other = kv.Value;
                if (other == null || other.Peer == null || other.Peer.ConnectionState != ConnectionState.Connected) continue;
                other.RelayActive = false;
                NetDataWriter notify = new NetDataWriter();
                notify.Put(RelayProtocol.MsgHostMigrated);
                notify.Put(true);
                notify.Put(room.Code);
                notify.Put(other.ClientId);
                other.Peer.Send(notify, DeliveryMethod.ReliableOrdered);
            }

            Console.WriteLine("[SRMP Relay] Migracion de Host completada en sala " + room.Code
                + " -> nuevo Host " + candidatePeer.EndPoint + " (" + room.ClientsById.Count + " clientes)");
        }

        private static void HandleCreateRoom(NetPeer hostPeer, string requested)
        {
            RoomState existing;
            if (RoomsByHostPeerId.TryGetValue(hostPeer.Id, out existing))
            {
                RoomsByCode.Remove(existing.Code);
                RoomsByHostPeerId.Remove(hostPeer.Id);
                foreach (KeyValuePair<int, ClientSession> kv in existing.ClientsById)
                {
                    if (kv.Value != null && kv.Value.Peer != null)
                    {
                        ClientsByPeerId.Remove(kv.Value.Peer.Id);
                    }
                }
                existing.ClientsById.Clear();
            }

            ClientSession prevClient;
            if (ClientsByPeerId.TryGetValue(hostPeer.Id, out prevClient))
            {
                ClientsByPeerId.Remove(hostPeer.Id);
                RoomState prevRoom;
                if (RoomsByCode.TryGetValue(prevClient.RoomCode, out prevRoom))
                {
                    prevRoom.ClientsById.Remove(prevClient.ClientId);
                }
            }

            string code = GenerateCode(requested);
            RoomState room = new RoomState
            {
                Code = code,
                HostPeer = hostPeer,
                LastActivityUtc = DateTime.UtcNow
            };
            RoomsByCode[code] = room;
            RoomsByHostPeerId[hostPeer.Id] = room;

            NetDataWriter w = new NetDataWriter();
            w.Put(RelayProtocol.MsgRoomCreated);
            w.Put(code);
            hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            Console.WriteLine("[SRMP Relay] Sala creada: " + code + " por " + hostPeer.EndPoint);
        }

        private static void HandleJoinRoom(NetPeer clientPeer, string code)
        {
            string norm = (code ?? "").Trim().ToUpperInvariant();
            RoomState room;
            if (string.IsNullOrEmpty(norm) || !RoomsByCode.TryGetValue(norm, out room) || room.HostPeer == null)
            {
                NetDataWriter err = new NetDataWriter();
                err.Put(RelayProtocol.MsgJoinError);
                err.Put("Sala no encontrada o sin Host activo: " + norm);
                clientPeer.Send(err, DeliveryMethod.ReliableOrdered);
                return;
            }

            ClientSession prevCs;
            if (ClientsByPeerId.TryGetValue(clientPeer.Id, out prevCs))
            {
                ClientsByPeerId.Remove(clientPeer.Id);
                RoomState prevRoom;
                if (RoomsByCode.TryGetValue(prevCs.RoomCode, out prevRoom))
                {
                    prevRoom.ClientsById.Remove(prevCs.ClientId);
                }
            }

            int clientId = room.NextClientId++;
            ClientSession cs = new ClientSession
            {
                ClientId = clientId,
                Peer = clientPeer,
                RoomCode = room.Code,
                RelayActive = false
            };
            room.ClientsById[clientId] = cs;
            ClientsByPeerId[clientPeer.Id] = cs;
            room.LastActivityUtc = DateTime.UtcNow;

            NetDataWriter w = new NetDataWriter();
            w.Put(RelayProtocol.MsgRoomFound);
            w.Put(room.Code);
            w.Put(clientId);
            clientPeer.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void HandleActivateRelay(NetPeer clientPeer, string code)
        {
            ClientSession cs;
            if (!ClientsByPeerId.TryGetValue(clientPeer.Id, out cs)) return;

            RoomState room;
            if (!RoomsByCode.TryGetValue(cs.RoomCode, out room) || room.HostPeer == null) return;

            if (!cs.RelayActive)
            {
                cs.RelayActive = true;
                NetDataWriter w = new NetDataWriter();
                w.Put(RelayProtocol.MsgRelayPeerConnected);
                w.Put(cs.ClientId);
                room.HostPeer.Send(w, DeliveryMethod.ReliableOrdered);
                Console.WriteLine("[SRMP Relay] Cliente #" + cs.ClientId + " en modo Relay en sala " + room.Code);
            }
        }

        private static DeliveryMethod ClampDeliveryForSize(NetPeer target, DeliveryMethod dm, int extraHeaderBytes, int dataLength)
        {
            if (dm == DeliveryMethod.Unreliable || dm == DeliveryMethod.Sequenced || dm == DeliveryMethod.ReliableSequenced)
            {
                if (dataLength + extraHeaderBytes > target.GetMaxSinglePacketSize(dm))
                {
                    return DeliveryMethod.ReliableUnordered;
                }
            }
            return dm;
        }

        private static void HandleRelayDataToHost(NetPeer clientPeer, NetPacketReader reader)
        {
            ClientSession cs;
            if (!ClientsByPeerId.TryGetValue(clientPeer.Id, out cs) || !cs.RelayActive) return;

            RoomState room;
            if (!RoomsByCode.TryGetValue(cs.RoomCode, out room) || room.HostPeer == null) return;
            if (reader.AvailableBytes < 2) return;

            DeliveryMethod dm;
            if (!IsValidDeliveryMethod(reader.GetByte(), out dm)) return;
            byte[] data = reader.GetRemainingBytes();
            dm = ClampDeliveryForSize(room.HostPeer, dm, 6, data.Length);

            NetDataWriter w = new NetDataWriter(false, data.Length + 6);
            w.Put(RelayProtocol.MsgRelayDataToHost);
            w.Put(cs.ClientId);
            w.Put(data);
            room.HostPeer.Send(w, 0, dm);
        }

        private static void HandleRelayDataToClient(NetPeer hostPeer, NetPacketReader reader)
        {
            RoomState room;
            if (!RoomsByHostPeerId.TryGetValue(hostPeer.Id, out room)) return;
            if (reader.AvailableBytes < 6) return;

            int targetClientId = reader.GetInt();
            DeliveryMethod dm;
            if (!IsValidDeliveryMethod(reader.GetByte(), out dm)) return;
            byte[] data = reader.GetRemainingBytes();

            ClientSession cs;
            if (room.ClientsById.TryGetValue(targetClientId, out cs) && cs.RelayActive && cs.Peer != null)
            {
                DeliveryMethod actualDm = ClampDeliveryForSize(cs.Peer, dm, 2, data.Length);
                NetDataWriter w = new NetDataWriter(false, data.Length + 2);
                w.Put(RelayProtocol.MsgRelayDataToClient);
                w.Put(data);
                cs.Peer.Send(w, 0, actualDm);
            }
        }

        private static void HandleRelayBroadcast(NetPeer hostPeer, NetPacketReader reader)
        {
            RoomState room;
            if (!RoomsByHostPeerId.TryGetValue(hostPeer.Id, out room)) return;
            if (reader.AvailableBytes < 2) return;

            DeliveryMethod dm;
            if (!IsValidDeliveryMethod(reader.GetByte(), out dm)) return;
            byte[] data = reader.GetRemainingBytes();

            foreach (KeyValuePair<int, ClientSession> kv in room.ClientsById)
            {
                ClientSession cs = kv.Value;
                if (cs.RelayActive && cs.Peer != null && cs.Peer.ConnectionState == ConnectionState.Connected)
                {
                    DeliveryMethod actualDm = ClampDeliveryForSize(cs.Peer, dm, 2, data.Length);
                    NetDataWriter w = new NetDataWriter(false, data.Length + 2);
                    w.Put(RelayProtocol.MsgRelayDataToClient);
                    w.Put(data);
                    cs.Peer.Send(w, 0, actualDm);
                }
            }
        }

        private static void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            RoomState hostRoom;
            if (RoomsByHostPeerId.TryGetValue(peer.Id, out hostRoom))
            {
                RoomsByHostPeerId.Remove(peer.Id);
                hostRoom.HostPeer = null;
                hostRoom.HostInternal = null;
                hostRoom.HostExternal = null;

                if (hostRoom.ClientsById.Count > 0)
                {
                    // Keep room alive during 12s grace window so elected client can claim Host without losing room code
                    hostRoom.HostDisconnectedAtUtc = DateTime.UtcNow;
                    hostRoom.LastActivityUtc = DateTime.UtcNow;
                    foreach (KeyValuePair<int, ClientSession> kv in hostRoom.ClientsById)
                    {
                        ClientSession cs = kv.Value;
                        if (cs == null || cs.Peer == null) continue;
                        cs.RelayActive = false;
                        if (cs.Peer.ConnectionState == ConnectionState.Connected)
                        {
                            NetDataWriter w = new NetDataWriter();
                            w.Put(RelayProtocol.MsgHostMigrated);
                            w.Put(false);
                            w.Put(hostRoom.Code);
                            cs.Peer.Send(w, DeliveryMethod.ReliableOrdered);
                        }
                    }
                    Console.WriteLine("[SRMP Relay] Host salio de sala " + hostRoom.Code + "; esperando migracion (" + hostRoom.ClientsById.Count + " clientes)...");
                    return;
                }

                RoomsByCode.Remove(hostRoom.Code);
                Console.WriteLine("[SRMP Relay] Sala cerrada: " + hostRoom.Code);
                return;
            }

            ClientSession clientSession;
            if (ClientsByPeerId.TryGetValue(peer.Id, out clientSession))
            {
                ClientsByPeerId.Remove(peer.Id);
                RoomState room;
                if (RoomsByCode.TryGetValue(clientSession.RoomCode, out room))
                {
                    room.ClientsById.Remove(clientSession.ClientId);
                    if (clientSession.RelayActive && room.HostPeer != null && room.HostPeer.ConnectionState == ConnectionState.Connected)
                    {
                        NetDataWriter w = new NetDataWriter();
                        w.Put(RelayProtocol.MsgRelayPeerDisconnected);
                        w.Put(clientSession.ClientId);
                        room.HostPeer.Send(w, DeliveryMethod.ReliableOrdered);
                    }
                }
            }
        }

        private static void CleanupStaleRooms()
        {
            DateTime now = DateTime.UtcNow;
            DateTime idleCutoff = now.AddMinutes(-5);
            DateTime migrationCutoff = now.AddSeconds(-12);
            List<RoomState> stale = null;
            foreach (KeyValuePair<string, RoomState> kv in RoomsByCode)
            {
                RoomState r = kv.Value;
                bool expiredMigration = r.HostPeer == null && r.HostDisconnectedAtUtc.HasValue && r.HostDisconnectedAtUtc.Value < migrationCutoff;
                if (expiredMigration || r.LastActivityUtc < idleCutoff)
                {
                    if (stale == null) stale = new List<RoomState>();
                    stale.Add(r);
                }
            }
            if (stale == null) return;
            for (int i = 0; i < stale.Count; i++)
            {
                RoomState room = stale[i];
                RoomsByCode.Remove(room.Code);
                if (room.HostPeer != null) RoomsByHostPeerId.Remove(room.HostPeer.Id);
                foreach (KeyValuePair<int, ClientSession> kv in room.ClientsById)
                {
                    ClientSession cs = kv.Value;
                    if (cs == null || cs.Peer == null) continue;
                    ClientsByPeerId.Remove(cs.Peer.Id);
                    if (cs.Peer.ConnectionState == ConnectionState.Connected)
                    {
                        NetDataWriter w = new NetDataWriter();
                        w.Put(RelayProtocol.MsgRoomClosed);
                        cs.Peer.Send(w, DeliveryMethod.ReliableOrdered);
                    }
                }
                room.ClientsById.Clear();
                Console.WriteLine("[SRMP Relay] Sala expirada/cerrada: " + room.Code);
            }
        }

        private static void StartCloudHttpServer(int cloudPort)
        {
            try
            {
                _cloudDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cloud_worlds");
                if (!Directory.Exists(_cloudDir)) Directory.CreateDirectory(_cloudDir);

                _cloudListener = new HttpListener();
                string prefix = "http://+:" + cloudPort + "/";
                _cloudListener.Prefixes.Add(prefix);
                try
                {
                    _cloudListener.Start();
                }
                catch
                {
                    _cloudListener = new HttpListener();
                    prefix = "http://localhost:" + cloudPort + "/";
                    _cloudListener.Prefixes.Add(prefix);
                    _cloudListener.Start();
                }

                Thread t = new Thread(CloudHttpLoop);
                t.IsBackground = true;
                t.Start();
                Console.WriteLine("[SRMP Cloud] Escuchando en " + prefix + " (GET /latest/{WorldUUID}, POST /upload/{WorldUUID})");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SRMP Cloud] No se pudo iniciar servidor HTTP de nube: " + ex.Message);
            }
        }

        private static void StopCloudHttpServer()
        {
            if (_cloudListener != null)
            {
                try { _cloudListener.Stop(); }
                catch { }
                _cloudListener = null;
            }
        }

        private static void CloudHttpLoop()
        {
            while (_cloudListener != null && _cloudListener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = _cloudListener.GetContext();
                    ThreadPool.QueueUserWorkItem(HandleCloudRequest, ctx);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[SRMP Cloud] Error en CloudHttpLoop: " + ex.Message);
                }
            }
        }

        private static string SanitizeWorldId(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            int maxLen = Math.Min(raw.Length, 64);
            StringBuilder sb = new StringBuilder(maxLen);
            for (int i = 0; i < maxLen; i++)
            {
                char c = raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static void HandleCloudRequest(object state)
        {
            HttpListenerContext ctx = state as HttpListenerContext;
            if (ctx == null) return;
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse resp = ctx.Response;
            try
            {
                string path = (req.Url != null ? req.Url.AbsolutePath : "").Trim('/');
                string[] segs = path.Split('/');
                if (segs.Length != 2)
                {
                    resp.StatusCode = 404;
                    return;
                }

                string action = segs[0].ToLowerInvariant();
                string worldId = SanitizeWorldId(segs[1]);
                string token = (req.Headers["X-SRMP-World-Token"] ?? string.Empty).Replace("|", "").Trim();
                if (string.IsNullOrEmpty(worldId) || string.IsNullOrEmpty(token))
                {
                    resp.StatusCode = 400;
                    return;
                }

                string bundlePath = Path.Combine(_cloudDir, worldId + ".bundle");
                string metaPath = Path.Combine(_cloudDir, worldId + ".meta");

                if (action == "latest" && string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] data = null;
                    int storedVersion = 0;
                    lock (CloudLock)
                    {
                        string storedToken = null;
                        if (File.Exists(metaPath))
                        {
                            string[] parts = File.ReadAllText(metaPath, Encoding.UTF8).Split('|');
                            if (parts.Length >= 2)
                            {
                                storedToken = parts[0];
                                int.TryParse(parts[1], out storedVersion);
                            }
                        }

                        if (!File.Exists(bundlePath) || string.IsNullOrEmpty(storedToken))
                        {
                            resp.StatusCode = 404;
                            return;
                        }
                        if (!string.Equals(storedToken, token, StringComparison.Ordinal))
                        {
                            resp.StatusCode = 403;
                            return;
                        }
                        data = File.ReadAllBytes(bundlePath);
                    }

                    // Write HTTP response OUTSIDE CloudLock so slow clients never block other cloud requests
                    resp.StatusCode = 200;
                    resp.Headers["X-SRMP-Save-Version"] = storedVersion.ToString();
                    resp.ContentType = "application/octet-stream";
                    resp.ContentLength64 = data.Length;
                    resp.OutputStream.Write(data, 0, data.Length);
                    return;
                }

                if (action == "upload" && string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    int baseVer = 0;
                    int newVer = 1;
                    int.TryParse(req.Headers["X-SRMP-Base-Version"] ?? "0", out baseVer);
                    int.TryParse(req.Headers["X-SRMP-New-Version"] ?? "1", out newVer);

                    // Pre-check auth & version before reading body
                    lock (CloudLock)
                    {
                        if (File.Exists(metaPath))
                        {
                            string[] parts = File.ReadAllText(metaPath, Encoding.UTF8).Split('|');
                            if (parts.Length >= 2)
                            {
                                string preToken = parts[0];
                                int preVer = 0;
                                int.TryParse(parts[1], out preVer);
                                if (!string.IsNullOrEmpty(preToken) && !string.Equals(preToken, token, StringComparison.Ordinal))
                                {
                                    resp.StatusCode = 403;
                                    return;
                                }
                                if (preVer > 0 && preVer > baseVer)
                                {
                                    resp.StatusCode = 409;
                                    resp.Headers["X-SRMP-Save-Version"] = preVer.ToString();
                                    return;
                                }
                            }
                        }
                    }

                    // Read HTTP request body OUTSIDE CloudLock
                    byte[] body;
                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                        {
                            ms.Write(buf, 0, n);
                            if (ms.Length > 24 * 1024 * 1024)
                            {
                                resp.StatusCode = 413;
                                return;
                            }
                        }
                        body = ms.ToArray();
                    }

                    int finalVer;
                    lock (CloudLock)
                    {
                        string storedToken = null;
                        int storedVersion = 0;
                        if (File.Exists(metaPath))
                        {
                            string[] parts = File.ReadAllText(metaPath, Encoding.UTF8).Split('|');
                            if (parts.Length >= 2)
                            {
                                storedToken = parts[0];
                                int.TryParse(parts[1], out storedVersion);
                            }
                        }

                        if (!string.IsNullOrEmpty(storedToken) && !string.Equals(storedToken, token, StringComparison.Ordinal))
                        {
                            resp.StatusCode = 403;
                            return;
                        }
                        if (storedVersion > 0 && storedVersion > baseVer)
                        {
                            resp.StatusCode = 409;
                            resp.Headers["X-SRMP-Save-Version"] = storedVersion.ToString();
                            return;
                        }

                        finalVer = Math.Max(newVer, storedVersion + 1);
                        string tmpPath = bundlePath + ".tmp." + Guid.NewGuid().ToString("N");
                        File.WriteAllBytes(tmpPath, body);
                        if (File.Exists(bundlePath)) File.Replace(tmpPath, bundlePath, null);
                        else File.Move(tmpPath, bundlePath);

                        string tmpMeta = metaPath + ".tmp." + Guid.NewGuid().ToString("N");
                        File.WriteAllText(tmpMeta, token + "|" + finalVer, Encoding.UTF8);
                        if (File.Exists(metaPath)) File.Replace(tmpMeta, metaPath, null);
                        else File.Move(tmpMeta, metaPath);
                    }

                    resp.StatusCode = 200;
                    resp.Headers["X-SRMP-Save-Version"] = finalVer.ToString();
                    Console.WriteLine("[SRMP Cloud] Mundo " + worldId + " guardado v" + finalVer + " (" + (body.Length / 1024) + " KB)");
                    return;
                }

                resp.StatusCode = 404;
            }
            catch (Exception ex)
            {
                try { resp.StatusCode = 500; }
                catch { }
                Console.WriteLine("[SRMP Cloud] Error HTTP: " + ex.Message);
            }
            finally
            {
                try { resp.Close(); }
                catch { }
            }
        }

        private static string GenerateCode(string requested)
        {
            string clean = (requested ?? "").Trim().ToUpperInvariant();
            if (clean.Length >= 4 && clean.Length <= 10 && !RoomsByCode.ContainsKey(clean))
            {
                return clean;
            }

            char[] chars = new char[6];
            for (int attempt = 0; attempt < 32; attempt++)
            {
                for (int i = 0; i < chars.Length; i++)
                {
                    chars[i] = CodeAlphabet[Rng.Next(CodeAlphabet.Length)];
                }
                string candidate = new string(chars);
                if (!RoomsByCode.ContainsKey(candidate)) return candidate;
            }
            return Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
        }
    }
}
