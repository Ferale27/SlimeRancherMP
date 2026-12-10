using System;
using System.Collections.Generic;
using System.Net;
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

        private static void Main(string[] args)
        {
            int port = 27016;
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

            Console.WriteLine("[SRMP Relay] Escuchando en UDP :" + port + " (NAT Punchthrough + Relay Fallback)");

            bool running = true;
            Console.CancelKeyPress += delegate (object s, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                running = false;
            };

            DateTime nextCleanup = DateTime.UtcNow.AddSeconds(15);
            while (running)
            {
                _net.PollEvents();
                _net.NatPunchModule.PollEvents();

                if (DateTime.UtcNow >= nextCleanup)
                {
                    nextCleanup = DateTime.UtcNow.AddSeconds(15);
                    CleanupStaleRooms();
                }

                Thread.Sleep(10);
            }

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

        private static void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            if (reader.AvailableBytes < 1) return;
            byte msgType = reader.GetByte();

            switch (msgType)
            {
                case RelayProtocol.MsgCreateRoom:
                    {
                        string requested = reader.AvailableBytes > 0 ? reader.GetString() : "";
                        HandleCreateRoom(peer, requested);
                    }
                    break;

                case RelayProtocol.MsgJoinRoom:
                    {
                        string code = reader.GetString();
                        HandleJoinRoom(peer, code);
                    }
                    break;

                case RelayProtocol.MsgActivateRelay:
                    {
                        string code = reader.GetString();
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
                        int clientId = reader.GetInt();
                        RoomState room;
                        if (RoomsByHostPeerId.TryGetValue(peer.Id, out room))
                        {
                            ClientSession cs;
                            if (room.ClientsById.TryGetValue(clientId, out cs))
                            {
                                room.ClientsById.Remove(clientId);
                                if (cs.Peer != null) _net.DisconnectPeer(cs.Peer);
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
            }
        }

        private static void HandleCreateRoom(NetPeer hostPeer, string requested)
        {
            RoomState existing;
            if (RoomsByHostPeerId.TryGetValue(hostPeer.Id, out existing))
            {
                RoomsByCode.Remove(existing.Code);
                RoomsByHostPeerId.Remove(hostPeer.Id);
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
            if (string.IsNullOrEmpty(norm) || !RoomsByCode.TryGetValue(norm, out room))
            {
                NetDataWriter err = new NetDataWriter();
                err.Put(RelayProtocol.MsgJoinError);
                err.Put("Sala no encontrada: " + norm);
                clientPeer.Send(err, DeliveryMethod.ReliableOrdered);
                return;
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

            DeliveryMethod dm = (DeliveryMethod)reader.GetByte();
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
            DeliveryMethod dm = (DeliveryMethod)reader.GetByte();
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

            DeliveryMethod dm = (DeliveryMethod)reader.GetByte();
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
                RoomsByCode.Remove(hostRoom.Code);
                foreach (KeyValuePair<int, ClientSession> kv in hostRoom.ClientsById)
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
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-5);
            List<RoomState> stale = null;
            foreach (KeyValuePair<string, RoomState> kv in RoomsByCode)
            {
                if (kv.Value.LastActivityUtc < cutoff)
                {
                    if (stale == null) stale = new List<RoomState>();
                    stale.Add(kv.Value);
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
